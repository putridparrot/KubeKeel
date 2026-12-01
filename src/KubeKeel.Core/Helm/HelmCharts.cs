using System.Text.Json;

namespace KubeKeel.Helm;

/// <summary>A chart repository helm knows (helm repo list).</summary>
public sealed record HelmRepo(string Name, string Url);

/// <summary>A chart version in a repository (helm search repo): "bitnami/nginx" 18.1.0.</summary>
public sealed record HelmChart(string Name, string Version, string? AppVersion, string? Description)
{
    /// <summary>The chart's name without its repository: "nginx".</summary>
    public string ShortName => Name[(Name.IndexOf('/') + 1)..];

    public string Repo => Name.Contains('/') ? Name[..Name.IndexOf('/')] : "";
}

/// <summary>Why a chart command can't run: a name or URL that isn't one.</summary>
public sealed class HelmArgumentException(string message) : ArgumentException(message);

/// <summary>
/// Chart repositories, searching them, and installing or upgrading a release from a chart, through the helm CLI (as
/// the user would, so repositories added here are helm's own: <c>helm repo add</c> in a terminal sees them too).
/// Values are passed as a file (<c>-f</c>) written for the one run and deleted after.
/// </summary>
public sealed class HelmCharts(HelmCli helm, string tempFolder)
{
    // ---------- repositories ----------

    public async Task<IReadOnlyList<HelmRepo>> ReposAsync(CancellationToken cancellationToken = default)
    {
        var result = await helm.RunAsync(["repo", "list", "--output", "json"], cancellationToken);
        if (!result.Success && result.Error?.Contains("no repositories", StringComparison.OrdinalIgnoreCase) == true)
        {
            return []; // helm's way of saying none
        }

        using var json = Json(result);
        return json.RootElement.EnumerateArray()
            .Select(r => new HelmRepo(Text(r, "name"), Text(r, "url")))
            .Where(r => r.Name.Length > 0)
            .ToList();
    }

    public static IReadOnlyList<string> RepoAddArgs(string name, string url)
    {
        CheckName(name, "repository name");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || url.Any(char.IsWhiteSpace))
        {
            throw new HelmArgumentException("The URL should be an http(s) address, e.g. https://charts.bitnami.com/bitnami.");
        }

        return ["repo", "add", name, url, "--force-update"];
    }

    public Task<HelmResult> AddRepoAsync(string name, string url, CancellationToken cancellationToken = default) =>
        helm.RunAsync(RepoAddArgs(name, url), cancellationToken);

    public Task<HelmResult> RemoveRepoAsync(string name, CancellationToken cancellationToken = default)
    {
        CheckName(name, "repository name");
        return helm.RunAsync(["repo", "remove", name], cancellationToken);
    }

    /// <summary>Fetches every repository's latest index (helm repo update), so new chart versions show.</summary>
    public Task<HelmResult> UpdateReposAsync(CancellationToken cancellationToken = default) =>
        helm.RunAsync(["repo", "update"], cancellationToken);

    // ---------- charts ----------

    /// <summary>
    /// Charts whose name or description match <paramref name="term"/> (all with an empty one): the latest version of
    /// each, or every version with <paramref name="versions"/>.
    /// </summary>
    public async Task<IReadOnlyList<HelmChart>> SearchAsync(string? term, bool versions = false, CancellationToken cancellationToken = default)
    {
        term = term?.Trim() ?? "";
        if (term.Length > 0 && !term.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/'))
        {
            throw new HelmArgumentException("Search for letters, digits, - _ . and /.");
        }

        List<string> args = ["search", "repo"];
        if (term.Length > 0)
        {
            args.Add(term);
        }

        args.AddRange(versions ? ["--versions", "--output", "json"] : ["--output", "json"]);
        var result = await helm.RunAsync(args, cancellationToken);
        using var json = Json(result);
        return json.RootElement.EnumerateArray()
            .Select(c => new HelmChart(Text(c, "name"), Text(c, "version"), NullIfEmpty(Text(c, "app_version")), NullIfEmpty(Text(c, "description"))))
            .Where(c => c.Name.Length > 0)
            .ToList();
    }

    /// <summary>Every version of one chart ("repo/chart"), newest first.</summary>
    public async Task<IReadOnlyList<HelmChart>> VersionsAsync(string chart, CancellationToken cancellationToken = default)
    {
        CheckChart(chart);

        // helm matches the term anywhere: keep exactly this chart (bitnami/nginx, not bitnami/nginx-ingress-controller)
        return (await SearchAsync(chart, versions: true, cancellationToken)).Where(c => c.Name == chart).ToList();
    }

    /// <summary>The repositories' charts called <paramref name="shortName"/> (a release knows its chart's name, not its repository).</summary>
    public async Task<IReadOnlyList<HelmChart>> FindAsync(string shortName, CancellationToken cancellationToken = default)
    {
        CheckName(shortName, "chart name");
        return (await SearchAsync(shortName, versions: false, cancellationToken)).Where(c => c.ShortName == shortName).ToList();
    }

    /// <summary>The chart's README or default values (helm show readme/values).</summary>
    public async Task<string> ShowAsync(string chart, string version, string what, CancellationToken cancellationToken = default)
    {
        CheckChart(chart);
        CheckVersion(version);
        if (what is not ("readme" or "values" or "chart"))
        {
            throw new HelmArgumentException($"helm show {what} isn't one KubeKeel asks for.");
        }

        var result = await helm.RunAsync(["show", what, chart, "--version", version], cancellationToken);
        return result.Success ? result.Output : throw new HelmCommandException(result);
    }

    // ---------- installing and upgrading ----------

    /// <summary>helm install RELEASE CHART --version V -n NS --create-namespace -f values.yaml.</summary>
    public static IReadOnlyList<string> InstallArgs(string context, string release, string ns, string chart, string version, string? valuesFile, bool dryRun)
    {
        CheckRelease(release);
        CheckNamespace(ns);
        CheckChart(chart);
        CheckVersion(version);
        return
        [
            $"--kube-context={context}", "--namespace", ns, "install", release, chart, "--version", version, "--create-namespace",
            .. valuesFile is null ? Array.Empty<string>() : ["-f", valuesFile],
            .. dryRun ? new[] { "--dry-run" } : []
        ];
    }

    /// <summary>
    /// helm upgrade RELEASE CHART --version V -n NS -f values.yaml. Without --reuse-values: the values given are the
    /// release's values, exactly (on top of the chart's defaults), so what the editor shows is what's applied.
    /// </summary>
    public static IReadOnlyList<string> UpgradeArgs(string context, string release, string ns, string chart, string version, string? valuesFile, bool dryRun)
    {
        CheckRelease(release);
        CheckNamespace(ns);
        CheckChart(chart);
        CheckVersion(version);
        return
        [
            $"--kube-context={context}", "--namespace", ns, "upgrade", release, chart, "--version", version,
            .. valuesFile is null ? Array.Empty<string>() : ["-f", valuesFile],
            .. dryRun ? new[] { "--dry-run" } : []
        ];
    }

    /// <summary>Runs an install or upgrade (args from <see cref="InstallArgs"/>/<see cref="UpgradeArgs"/> with a values file
    /// placeholder), with <paramref name="values"/> written to a temporary file for it.</summary>
    public async Task<HelmResult> RunWithValuesAsync(Func<string?, IReadOnlyList<string>> args, string? values, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(values))
        {
            return await helm.RunAsync(args(null), cancellationToken);
        }

        Directory.CreateDirectory(tempFolder);
        var file = Path.Combine(tempFolder, $"values-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(file, values, cancellationToken);
        try
        {
            return await helm.RunAsync(args(file), cancellationToken);
        }
        finally
        {
            try
            {
                File.Delete(file); // values often hold passwords
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>The command as shown to the user: the values file as "values.yaml", without the context flag.</summary>
    public static string Display(IReadOnlyList<string> args, string? valuesFile) =>
        HelmCli.Display(valuesFile is null ? args : args.Select(a => a == valuesFile ? "values.yaml" : a).ToList());

    // ---------- checks: everything here goes on helm's command line ----------

    // a release name: lowercase letters, digits and -, up to 53 (helm's own rule)
    public static string? ReleaseProblem(string name) =>
        name.Length is 0 or > 53 || !name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') || name.StartsWith('-') || name.EndsWith('-')
            ? "A release name is lowercase letters, digits and -, up to 53 characters, not starting or ending with -."
            : null;

    public static string? NamespaceProblem(string ns) =>
        ns.Length is 0 or > 63 || !ns.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') || ns.StartsWith('-') || ns.EndsWith('-')
            ? "A namespace is lowercase letters, digits and -, up to 63 characters."
            : null;

    private static void CheckRelease(string name)
    {
        if (ReleaseProblem(name) is { } problem)
        {
            throw new HelmArgumentException(problem);
        }
    }

    private static void CheckNamespace(string ns)
    {
        if (NamespaceProblem(ns) is { } problem)
        {
            throw new HelmArgumentException(problem);
        }
    }

    private static void CheckName(string name, string what)
    {
        if (name.Length is 0 or > 100 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') || name.StartsWith('-'))
        {
            throw new HelmArgumentException($"\"{name}\" isn't a {what} (letters, digits, - _ .).");
        }
    }

    private static void CheckChart(string chart)
    {
        var parts = chart.Split('/');
        if (parts.Length != 2)
        {
            throw new HelmArgumentException($"\"{chart}\" isn't a chart from a repository (repo/chart).");
        }

        CheckName(parts[0], "repository name");
        CheckName(parts[1], "chart name");
    }

    private static void CheckVersion(string version)
    {
        if (version.Length is 0 or > 64 || !version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+') || version.StartsWith('-'))
        {
            throw new HelmArgumentException($"\"{version}\" isn't a chart version.");
        }
    }

    // ---------- helpers ----------

    private static JsonDocument Json(HelmResult result)
    {
        if (!result.Success)
        {
            throw new HelmCommandException(result);
        }

        try
        {
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Output) ? "[]" : result.Output);
        }
        catch (JsonException)
        {
            throw new HelmCommandException(result with { Success = false, Error = $"helm didn't answer with JSON: {result.Output.Split('\n')[0]}" });
        }
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
}

/// <summary>A helm command failed (or helm isn't installed); the message is what to tell the user.</summary>
public sealed class HelmCommandException(HelmResult result) : Exception(result.Error ?? "helm failed")
{
    public HelmResult Result { get; } = result;
}
