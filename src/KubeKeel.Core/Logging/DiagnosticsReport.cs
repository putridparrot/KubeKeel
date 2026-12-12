using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using KubeKeel.Clusters;
using KubeKeel.Settings;

namespace KubeKeel.Logging;

/// <summary>
/// What to paste into a bug report (Settings → Copy diagnostics): the app and OS, the kubeconfig's shape (how many
/// contexts, how the current one signs in, its Kubernetes version), tools, the settings that change behaviour, and
/// the recent log. Context names, server addresses and credentials are left out; the home folder shows as ~.
/// It's shown before it's copied, and nothing is sent anywhere.
/// </summary>
public static class DiagnosticsReport
{
    private const int LogLines = 100;

    public static async Task<string> BuildAsync(IClusterManager clusters, string? currentContext, AppSettings settings, AppLog log,
        CancellationToken cancellationToken = default)
    {
        var text = new StringBuilder();
        void Line(string line = "") => text.Append(line).Append('\n');

        Line($"{AppIdentity.DisplayName} {AppIdentity.Version}{(AppIdentity.IsLocalBuild ? " (local build)" : "")}{(AppIdentity.IsStoreInstall ? " (Microsoft Store)" : "")}");
        Line($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        Line($".NET: {RuntimeInformation.FrameworkDescription}");
        Line($"Running for: {FormatSpan(DateTime.Now - Process.GetCurrentProcess().StartTime)}");
        Line();

        Line("## Kubeconfig");
        try
        {
            var load = clusters.LastLoad;
            Line($"Files: {string.Join(", ", clusters.KubeConfigPaths)}");
            Line($"Contexts: {load.Contexts.Count}");
            foreach (var error in load.Errors)
            {
                Line($"Couldn't read {error.File}: {error.Message}");
            }

            if (currentContext is { Length: > 0 } && load.Contexts.FirstOrDefault(c => c.Name == currentContext) is { } context)
            {
                var plugin = CredentialPlugins.For(load.Configuration, context.UserName);
                Line($"Current context: signs in with {(plugin is null ? "a token or certificate" : $"a credential plugin ({Path.GetFileName(plugin.Command)})")}" +
                     $"{(settings.ProtectedContexts.Contains(currentContext) ? ", protected" : "")}");
                Line($"Its Kubernetes: {await ServerVersionAsync(clusters, currentContext, cancellationToken)}");
            }
            else
            {
                Line("Current context: none");
            }

            Line($"Open connections: {clusters.Connections.Count}");
        }
        catch (Exception e)
        {
            Line($"(couldn't read: {e.Message})");
        }

        Line();
        Line("## Tools");
        Line($"kubectl: {await ToolVersionAsync("kubectl", ["version", "--client", "-o", "yaml"], "gitVersion:", cancellationToken)}");
        Line($"helm: {await ToolVersionAsync("helm", ["version", "--short"], null, cancellationToken)}");

        Line();
        Line("## Settings");
        Line($"Theme {settings.Theme}; connect timeout {settings.ConnectTimeoutSeconds}s; terminal {settings.Terminal}; update check {(settings.CheckForUpdates ? "on" : "off")}");
        Line($"Protected contexts: {settings.ProtectedContexts.Count}; Insights rules turned off: {(settings.DisabledInsights.Count == 0 ? "none" : string.Join(", ", settings.DisabledInsights))}");
        Line($"Your files: {Count("templates")} templates, {Count("insights")} Insights rule files, {Count("diagnostics")} diagnostics recipes");

        Line();
        Line($"## Recent log (last {LogLines} lines{(log.CurrentFile is { } file ? $"; today's file: {file}" : "")})");
        var recent = log.Recent(LogLines);
        if (recent.Count == 0)
        {
            Line("(nothing logged this session)");
        }

        foreach (var line in recent)
        {
            Line(line);
        }

        return Anonymise(AppLog.Redact(text.ToString()), clusters);
    }

    /// <summary>
    /// The kubeconfig's own names (contexts, clusters, users) and server hosts, wherever they appear (an error
    /// message, a log line), replaced by placeholders: they can name customers, environments and internal hosts.
    /// </summary>
    public static string Anonymise(string text, IClusterManager clusters)
    {
        var replacements = new List<(string Value, string With)>();
        try
        {
            var load = clusters.LastLoad;
            var i = 0;
            foreach (var context in load.Contexts)
            {
                i++;
                replacements.Add((context.Name, $"<context {i}>"));
                if (context.ClusterName is { } cluster) replacements.Add((cluster, $"<cluster {i}>"));
                if (context.UserName is { } user) replacements.Add((user, $"<user {i}>"));
                if (Uri.TryCreate(context.Server, UriKind.Absolute, out var server)) replacements.Add((server.Host, $"<server {i}>"));
            }
        }
        catch (Exception)
        {
            return text;
        }

        // longest first, so a name containing another is replaced whole; whole words only, so "dev" leaves "device"
        foreach (var (value, with) in replacements.Where(r => r.Value.Length >= 2).DistinctBy(r => r.Value).OrderByDescending(r => r.Value.Length))
        {
            text = System.Text.RegularExpressions.Regex.Replace(text, $@"(?<![\w.-]){System.Text.RegularExpressions.Regex.Escape(value)}(?![\w-])", with);
        }

        return text;
    }

    private static async Task<string> ServerVersionAsync(IClusterManager clusters, string context, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            // off this thread: opening a connection can run a credential plugin
            var version = await Task.Run(() => clusters.GetConnection(context).Api.GetAsync("/version", timeout.Token), timeout.Token);
            return version.TryGetProperty("gitVersion", out var v) ? v.GetString() ?? "?" : "?";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return "didn't answer within 5s";
        }
        catch (Exception e)
        {
            return $"unreachable ({e.Message})";
        }
    }

    private static async Task<string> ToolVersionAsync(string tool, string[] args, string? line, CancellationToken cancellationToken)
    {
        try
        {
            var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in args)
            {
                start.ArgumentList.Add(arg);
            }

            using var process = Process.Start(start)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);

            var version = line is null
                ? output.Trim()
                : output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(line, StringComparison.Ordinal))?[line.Length..].Trim();
            return string.IsNullOrEmpty(version) ? "installed (version unknown)" : version;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return "not found on PATH";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return "didn't answer within 5s";
        }
    }

    private static int Count(string folder)
    {
        var path = AppIdentity.DataFile(folder);
        return Directory.Exists(path) ? Directory.EnumerateFiles(path, "*.y*ml").Count() : 0;
    }

    private static string FormatSpan(TimeSpan span) =>
        span.TotalDays >= 1 ? $"{(int)span.TotalDays}d {span.Hours}h" : span.TotalHours >= 1 ? $"{(int)span.TotalHours}h {span.Minutes}m" : $"{(int)span.TotalMinutes}m";
}
