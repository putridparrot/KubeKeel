using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace KubeKeel.Helm;

/// <param name="NotInstalled">helm couldn't be started at all (not installed, or not on PATH).</param>
public sealed record HelmResult(bool Success, string Output, string? Error, bool NotInstalled = false)
{
    public static HelmResult Missing { get; } = new(false, "", HelmCli.NotInstalledMessage, NotInstalled: true);
}

/// <summary>What a run needs: the program, its arguments, and environment variables to add.</summary>
public sealed record HelmInvocation(string FileName, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment);

/// <summary>
/// Runs the helm CLI for what changing a release needs (rollback, uninstall): writing Helm's release records the
/// way helm does is subtle, so the app asks helm itself. helm isn't checked for up front; if it can't be started,
/// the result says so (<see cref="HelmResult.NotInstalled"/>) with how to install it.
/// </summary>
public sealed class HelmCli
{
    public const string NotInstalledMessage =
        "Helm isn't installed, or isn't on your PATH. Install it (Windows: winget install Helm.Helm; macOS: brew install helm; " +
        "Linux: see https://helm.sh/docs/intro/install/) and try again; KubeKeel finds it on the next attempt.";

    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    private readonly Func<HelmInvocation, CancellationToken, Task<(int ExitCode, string Output, string Error)>> _run;
    private readonly Func<IReadOnlyList<string>> _kubeConfigPaths;

    /// <param name="kubeConfigPaths">The kubeconfig files KubeKeel reads, so helm sees the same contexts.</param>
    /// <param name="run">Runs the process (replaceable for tests); throws Win32Exception when it can't be started.</param>
    public HelmCli(IReadOnlyList<string> kubeConfigPaths,
        Func<HelmInvocation, CancellationToken, Task<(int ExitCode, string Output, string Error)>>? run = null)
        : this(() => kubeConfigPaths, run)
    {
    }

    /// <param name="kubeConfigPaths">Read on each run, so clusters added in the app are seen too.</param>
    /// <param name="run">Runs the process (replaceable for tests); throws Win32Exception when it can't be started.</param>
    /// <param name="environmentFor">
    /// Extra variables for a context (its sign-in profile), so helm's credential plugin signs in as KubeKeel's does.
    /// </param>
    public HelmCli(Func<IReadOnlyList<string>> kubeConfigPaths,
        Func<HelmInvocation, CancellationToken, Task<(int ExitCode, string Output, string Error)>>? run = null,
        Func<string, IReadOnlyDictionary<string, string>>? environmentFor = null)
    {
        _kubeConfigPaths = kubeConfigPaths;
        _run = run ?? RunProcessAsync;
        _environmentFor = environmentFor ?? (_ => new Dictionary<string, string>());
    }

    private readonly Func<string, IReadOnlyDictionary<string, string>> _environmentFor;

    /// <summary>helm rollback NAME REVISION: a new revision that restores the given one's chart and values.</summary>
    public static IReadOnlyList<string> RollbackArgs(string context, HelmRelease release, int revision, bool dryRun) =>
        [.. Common(context, release), "rollback", release.Name, revision.ToString(System.Globalization.CultureInfo.InvariantCulture), .. DryRun(dryRun)];

    /// <summary>helm uninstall NAME: deletes the release's objects and (unless kept) its history.</summary>
    public static IReadOnlyList<string> UninstallArgs(string context, HelmRelease release, bool dryRun) =>
        [.. Common(context, release), "uninstall", release.Name, .. DryRun(dryRun)];

    /// <summary>The command as a user would type it (for the hover/copy button): without the context flags.</summary>
    public static string Display(IReadOnlyList<string> args) =>
        "helm " + string.Join(" ", args.SkipWhile(a => a.StartsWith("--kube-context", StringComparison.Ordinal)).Select(Quote));

    public Task<HelmResult> RollbackAsync(string context, HelmRelease release, int revision, bool dryRun, CancellationToken cancellationToken = default) =>
        RunAsync(RollbackArgs(context, release, revision, dryRun), cancellationToken);

    public Task<HelmResult> UninstallAsync(string context, HelmRelease release, bool dryRun, CancellationToken cancellationToken = default) =>
        RunAsync(UninstallArgs(context, release, dryRun), cancellationToken);

    public async Task<HelmResult> RunAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default)
    {
        var environment = new Dictionary<string, string>();
        var paths = _kubeConfigPaths();
        if (paths.Count > 0)
        {
            environment["KUBECONFIG"] = string.Join(Path.PathSeparator, paths);
        }

        // the context's sign-in profile, if it has one (the args start with --kube-context=...)
        if (args.FirstOrDefault(a => a.StartsWith("--kube-context=", StringComparison.Ordinal)) is { } contextArg)
        {
            foreach (var (name, value) in _environmentFor(contextArg["--kube-context=".Length..]))
            {
                environment[name] = value;
            }
        }

        try
        {
            var (exitCode, output, error) = await _run(new HelmInvocation("helm", args, environment), cancellationToken);
            return exitCode == 0
                ? new HelmResult(true, output.Trim(), null)
                : new HelmResult(false, output.Trim(), string.IsNullOrWhiteSpace(error) ? $"helm exited with code {exitCode}" : error.Trim());
        }
        catch (Win32Exception)
        {
            return HelmResult.Missing; // the program couldn't be started: not installed / not on PATH
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new HelmResult(false, "", $"helm didn't finish within {Timeout.TotalMinutes:0} minutes.");
        }
    }

    // the context first, so helm talks to the cluster KubeKeel is showing; -n the release's namespace
    private static IEnumerable<string> Common(string context, HelmRelease release) =>
        [$"--kube-context={context}", "--namespace", release.Namespace];

    private static IEnumerable<string> DryRun(bool dryRun) => dryRun ? ["--dry-run"] : [];

    private static string Quote(string arg) => arg.Contains(' ') ? $"\"{arg}\"" : arg;

    private static async Task<(int, string, string)> RunProcessAsync(HelmInvocation invocation, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(invocation.FileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in invocation.Arguments)
        {
            start.ArgumentList.Add(arg); // passed as separate arguments: no shell, no quoting problems
        }

        foreach (var (name, value) in invocation.Environment)
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start) ?? throw new Win32Exception("helm couldn't be started");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);

        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return (process.ExitCode, await output, await error);
    }
}
