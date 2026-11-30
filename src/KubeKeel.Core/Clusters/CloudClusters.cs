using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace KubeKeel.Clusters;

/// <summary>A subscription (Azure) or project (Google) to list clusters in.</summary>
public sealed record CloudAccount(string Id, string Name, bool IsDefault);

/// <summary>A cluster a cloud account has (AKS, EKS, GKE), to add.</summary>
/// <param name="Group">Azure: the resource group. AWS: the region. Google: the project.</param>
/// <param name="Location">Azure: the region. AWS: the region. Google: the zone or region.</param>
/// <param name="Account">Azure: the subscription id; null otherwise.</param>
public sealed record CloudCluster(CloudSignIn Cloud, string Name, string Group, string Location, string? Account)
{
    public string Label => Cloud switch
    {
        CloudSignIn.Azure => $"{Name} ({Group}, {Location})",
        CloudSignIn.Aws => $"{Name} ({Location})",
        _ => $"{Name} ({Location}, {Group})"
    };
}

/// <summary>A cloud CLI command (and the variables it runs with).</summary>
public sealed record CliInvocation(string Program, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment);

/// <summary>How a CLI command ended. <see cref="NotFound"/>: the program isn't installed (or not on the PATH).</summary>
public sealed record CliResult(int ExitCode, string Output, string Error, bool NotFound = false);

/// <summary>A cloud CLI said no: not installed, not signed in, no permission... <see cref="Exception.Message"/> says what to do.</summary>
public sealed class CloudCliException(string message) : Exception(message);

/// <summary>
/// Lists the clusters a cloud account has and fetches their kubeconfig, through the cloud's own CLI (az, aws, gcloud),
/// as the user would by hand: <c>az aks get-credentials</c>, <c>aws eks update-kubeconfig</c>,
/// <c>gcloud container clusters get-credentials</c>. The kubeconfig is written to a temporary file (never the user's
/// own) and returned as text, for the Add cluster dialog to check and save.
/// <para>
/// A sign-in profile (see <see cref="SignInProfiles"/>) picks which account: the CLI runs with its variables, so
/// STG/PROD's account can be listed without signing out of DEV/TST's.
/// </para>
/// </summary>
public sealed class CloudClusters
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    private readonly Func<CliInvocation, CancellationToken, Task<CliResult>> _run;
    private readonly string _signInFolder;
    private readonly string _tempFolder;

    /// <param name="signInFolder">Where sign-in profiles keep their CLI configuration (~/.kubekeel/sign-in).</param>
    /// <param name="tempFolder">Where the fetched kubeconfig is written before it's read back (and deleted).</param>
    /// <param name="run">Runs a command (replaceable for tests).</param>
    public CloudClusters(string signInFolder, string tempFolder, Func<CliInvocation, CancellationToken, Task<CliResult>>? run = null)
    {
        _signInFolder = signInFolder;
        _tempFolder = tempFolder;
        _run = run ?? RunProcessAsync;
    }

    // ---------- accounts ----------

    /// <summary>Azure subscriptions (az account list), or Google projects (gcloud projects list); none for AWS.</summary>
    public async Task<IReadOnlyList<CloudAccount>> AccountsAsync(CloudSignIn cloud, string? profile, CancellationToken cancellationToken = default)
    {
        switch (cloud)
        {
            case CloudSignIn.Azure:
            {
                using var json = await JsonAsync(cloud, profile, "az", ["account", "list", "--output", "json"], cancellationToken);
                return json.RootElement.EnumerateArray()
                    .Select(a => new CloudAccount(Text(a, "id"), Text(a, "name"), a.TryGetProperty("isDefault", out var d) && d.ValueKind == JsonValueKind.True))
                    .Where(a => a.Id.Length > 0)
                    .OrderByDescending(a => a.IsDefault).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            case CloudSignIn.Google:
            {
                var current = await DefaultScopeAsync(cloud, profile, cancellationToken);
                using var json = await JsonAsync(cloud, profile, "gcloud", ["projects", "list", "--format=json"], cancellationToken);
                return json.RootElement.EnumerateArray()
                    .Select(p => Text(p, "projectId"))
                    .Where(id => id.Length > 0)
                    .Select(id => new CloudAccount(id, id, id == current))
                    .OrderByDescending(a => a.IsDefault).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            default:
                return [];
        }
    }

    /// <summary>
    /// The CLI's own default for where to look: AWS's region (aws configure get region), Google's project; null when
    /// it has none (or for Azure, whose default subscription comes with <see cref="AccountsAsync"/>).
    /// </summary>
    public async Task<string?> DefaultScopeAsync(CloudSignIn cloud, string? profile, CancellationToken cancellationToken = default)
    {
        var (program, args) = cloud switch
        {
            CloudSignIn.Aws => ("aws", new[] { "configure", "get", "region" }),
            CloudSignIn.Google => ("gcloud", new[] { "config", "get-value", "project" }),
            _ => ("", Array.Empty<string>())
        };

        if (program.Length == 0)
        {
            return null;
        }

        var result = await _run(new CliInvocation(program, args, Environment(cloud, profile)), cancellationToken);
        var value = result.ExitCode == 0 ? result.Output.Trim() : "";
        return value.Length > 0 && !value.Contains(' ') ? value : null;
    }

    // ---------- clusters ----------

    /// <param name="scope">Azure: the subscription id. AWS: the region. Google: the project.</param>
    public async Task<IReadOnlyList<CloudCluster>> ListAsync(CloudSignIn cloud, string? profile, string scope, CancellationToken cancellationToken = default)
    {
        Check(scope, cloud switch { CloudSignIn.Azure => "subscription", CloudSignIn.Aws => "region", _ => "project" });

        switch (cloud)
        {
            case CloudSignIn.Azure:
            {
                using var json = await JsonAsync(cloud, profile, "az", ["aks", "list", "--subscription", scope, "--output", "json"], cancellationToken);
                return json.RootElement.EnumerateArray()
                    .Select(c => new CloudCluster(cloud, Text(c, "name"), Text(c, "resourceGroup"), Text(c, "location"), scope))
                    .Where(c => c.Name.Length > 0)
                    .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            case CloudSignIn.Aws:
            {
                using var json = await JsonAsync(cloud, profile, "aws", ["eks", "list-clusters", "--region", scope, "--output", "json"], cancellationToken);
                return json.RootElement.TryGetProperty("clusters", out var names)
                    ? names.EnumerateArray().Select(n => n.GetString() ?? "").Where(n => n.Length > 0)
                        .Select(n => new CloudCluster(cloud, n, scope, scope, null))
                        .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList()
                    : [];
            }
            case CloudSignIn.Google:
            {
                using var json = await JsonAsync(cloud, profile, "gcloud", ["container", "clusters", "list", "--project", scope, "--format=json"], cancellationToken);
                return json.RootElement.EnumerateArray()
                    .Select(c => new CloudCluster(cloud, Text(c, "name"), scope, Text(c, "location") is { Length: > 0 } l ? l : Text(c, "zone"), null))
                    .Where(c => c.Name.Length > 0)
                    .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            default:
                return [];
        }
    }

    /// <summary>
    /// The kubeconfig for <paramref name="clusters"/> (one file, one context each), fetched with the CLI's own command
    /// into a temporary file, read and deleted. AKS clusters that sign in through kubelogin are switched to its
    /// azurecli login (kubelogin convert-kubeconfig), the one that uses the Azure CLI's sign-in, and so the profile's.
    /// </summary>
    /// <param name="adminCredentials">AKS only: the cluster admin's credentials (--admin), where local accounts are on.</param>
    public async Task<string> KubeconfigAsync(IReadOnlyList<CloudCluster> clusters, string? profile, bool adminCredentials = false,
        CancellationToken cancellationToken = default)
    {
        if (clusters.Count == 0)
        {
            throw new CloudCliException("Pick at least one cluster.");
        }

        Directory.CreateDirectory(_tempFolder);
        var file = Path.Combine(_tempFolder, $"cloud-{Guid.NewGuid():N}.yaml");
        try
        {
            foreach (var cluster in clusters)
            {
                foreach (var value in new[] { cluster.Name, cluster.Group, cluster.Location, cluster.Account ?? "" }.Where(v => v.Length > 0))
                {
                    Check(value, "name");
                }

                var environment = new Dictionary<string, string>(Environment(cluster.Cloud, profile));
                var (program, args) = cluster.Cloud switch
                {
                    CloudSignIn.Azure => ("az", new List<string>
                    {
                        "aks", "get-credentials", "--name", cluster.Name, "--resource-group", cluster.Group,
                        "--subscription", cluster.Account ?? "", "--file", file, "--overwrite-existing", "--only-show-errors"
                    }),
                    // --alias: the context is named after the cluster, not its ARN
                    CloudSignIn.Aws => ("aws", ["eks", "update-kubeconfig", "--name", cluster.Name, "--region", cluster.Location, "--kubeconfig", file, "--alias", cluster.Name]),
                    CloudSignIn.Google => ("gcloud", ["container", "clusters", "get-credentials", cluster.Name, "--location", cluster.Location, "--project", cluster.Group, "--quiet"]),
                    _ => throw new CloudCliException("Not a cloud cluster.")
                };

                if (cluster.Cloud == CloudSignIn.Azure && adminCredentials)
                {
                    args.Add("--admin");
                }

                if (cluster.Cloud == CloudSignIn.Google)
                {
                    environment["KUBECONFIG"] = file; // gcloud writes where KUBECONFIG points
                }

                await RunAsync(cluster.Cloud, program, args, environment, cancellationToken);
            }

            if (!File.Exists(file))
            {
                throw new CloudCliException("The CLI finished but wrote no kubeconfig.");
            }

            // kubelogin's default (devicecode) keeps its own token cache and asks for a code in a terminal; azurecli
            // uses the Azure CLI's sign-in, which a profile picks and KubeKeel can use without a prompt
            if (clusters.Any(c => c.Cloud == CloudSignIn.Azure) && File.ReadAllText(file).Contains("kubelogin", StringComparison.Ordinal))
            {
                var converted = await _run(new CliInvocation("kubelogin", ["convert-kubeconfig", "--login", "azurecli", "--kubeconfig", file],
                    Environment(CloudSignIn.Azure, profile)), cancellationToken);
                if (converted.NotFound)
                {
                    throw new CloudCliException("These clusters sign in with Entra ID, which needs kubelogin: install it (az aks install-cli, or winget install Microsoft.Azure.Kubelogin) and try again.");
                }

                if (converted.ExitCode != 0)
                {
                    throw new CloudCliException($"kubelogin couldn't switch the kubeconfig to Azure CLI sign-in: {LastLine(converted.Error)}");
                }
            }

            return await File.ReadAllTextAsync(file, cancellationToken);
        }
        finally
        {
            try
            {
                File.Delete(file); // it may hold credentials; the dialog has the text
            }
            catch (IOException)
            {
            }
        }
    }

    // ---------- helpers ----------

    private IReadOnlyDictionary<string, string> Environment(CloudSignIn cloud, string? profile) =>
        string.IsNullOrEmpty(profile) || SignInProfiles.Problem(profile) is not null
            ? new Dictionary<string, string>()
            : SignInProfiles.Environment(cloud, profile, _signInFolder);

    private async Task<JsonDocument> JsonAsync(CloudSignIn cloud, string? profile, string program, IReadOnlyList<string> args,
        CancellationToken cancellationToken)
    {
        var output = await RunAsync(cloud, program, args, Environment(cloud, profile), cancellationToken);
        try
        {
            return JsonDocument.Parse(output.Length == 0 ? "[]" : output);
        }
        catch (JsonException)
        {
            throw new CloudCliException($"{program} didn't answer with JSON: {LastLine(output)}");
        }
    }

    private async Task<string> RunAsync(CloudSignIn cloud, string program, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken)
    {
        var result = await _run(new CliInvocation(program, args, environment), cancellationToken);
        if (result.NotFound)
        {
            throw new CloudCliException($"\"{program}\" isn't installed (or isn't on the PATH KubeKeel sees). {InstallHint(cloud)}");
        }

        if (result.ExitCode != 0)
        {
            throw new CloudCliException($"{program} {string.Join(' ', args.Take(2))} failed: {LastLine(result.Error.Length > 0 ? result.Error : result.Output)} {SignInHint(cloud, result.Error)}".TrimEnd());
        }

        return result.Output;
    }

    private static string InstallHint(CloudSignIn cloud) => cloud switch
    {
        CloudSignIn.Azure => "Install the Azure CLI (winget install Microsoft.AzureCLI, or see learn.microsoft.com/cli/azure/install-azure-cli).",
        CloudSignIn.Aws => "Install the AWS CLI version 2 (see aws.amazon.com/cli).",
        CloudSignIn.Google => "Install the Google Cloud CLI (see cloud.google.com/sdk/docs/install).",
        _ => ""
    };

    private static string SignInHint(CloudSignIn cloud, string error)
    {
        bool Says(params string[] phrases) => phrases.Any(p => error.Contains(p, StringComparison.OrdinalIgnoreCase));

        return cloud switch
        {
            CloudSignIn.Azure when Says("az login", "AADSTS", "Please run 'az login'", "No subscription") =>
                "Sign in first: Sign in below (or az login).",
            CloudSignIn.Aws when Says("sso login", "ExpiredToken", "Unable to locate credentials", "could not be found") =>
                "Sign in first: Sign in below (aws sso login), or check the profile name.",
            CloudSignIn.Google when Says("gcloud auth login", "Reauthentication", "do not currently have an active account") =>
                "Sign in first: Sign in below (gcloud auth login).",
            _ => ""
        };
    }

    // names and ids from the CLIs, and what the user typed, go on a command line: nothing that a shell could read as
    // more than one argument or a command (the Azure CLI is a .cmd on Windows, run by cmd.exe)
    private static void Check(string value, string what)
    {
        if (value.Length == 0 || value.Length > 256 || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/' or '@'))
        {
            throw new CloudCliException($"\"{value}\" isn't a {what} KubeKeel can pass to the CLI.");
        }
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string LastLine(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var line = lines.LastOrDefault(l => !l.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase)) ?? lines.LastOrDefault() ?? "(nothing)";
        return line.Length > 400 ? line[..400] + "…" : line;
    }

    // ---------- running ----------

    /// <summary>
    /// Finds a program on the PATH as a shell would: on Windows with PATHEXT (the Azure CLI is az.cmd, which
    /// Process.Start doesn't find by its bare name).
    /// </summary>
    public static string? Resolve(string program)
    {
        if (Path.IsPathRooted(program))
        {
            return File.Exists(program) ? program : null;
        }

        var extensions = OperatingSystem.IsWindows()
            ? (System.Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];
        foreach (var folder in (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(folder.Trim('"'), program + extension);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static Task<CliResult> RunProcessAsync(CliInvocation invocation, CancellationToken cancellationToken) =>
        RunProcessAsync(invocation, Timeout, cancellationToken);

    /// <summary>Runs a CLI found on the PATH (see <see cref="Resolve"/>): its output, or NotFound; killed after <paramref name="limit"/>.</summary>
    public static async Task<CliResult> RunProcessAsync(CliInvocation invocation, TimeSpan limit, CancellationToken cancellationToken)
    {
        if (Resolve(invocation.Program) is not { } path)
        {
            return new CliResult(-1, "", "", NotFound: true);
        }

        var start = new ProcessStartInfo(path)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true, // nothing to answer a prompt with: it fails rather than waits
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in invocation.Arguments)
        {
            start.ArgumentList.Add(arg);
        }

        foreach (var (name, value) in invocation.Environment)
        {
            start.Environment[name] = value;
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new Win32Exception();
        }
        catch (Win32Exception)
        {
            return new CliResult(-1, "", "", NotFound: true);
        }

        using (process)
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(limit);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                return new CliResult(-1, "", $"{invocation.Program} didn't finish within {limit.TotalMinutes:0} minutes (is it waiting for something, a sign-in say?)");
            }

            return new CliResult(process.ExitCode, await output, await error);
        }
    }
}
