namespace KubePilot.Clusters;

/// <summary>
/// Points a terminal at one context and namespace without touching the user's kubeconfig. kubectl merges the files
/// in KUBECONFIG and the first to set something wins, so a tiny file listed first, holding just the context (by name,
/// with its cluster, user and the chosen namespace) and current-context, selects it for that terminal only. No
/// credentials are copied: those stay in the user's own files, listed after it.
/// </summary>
public static class TerminalKubeconfig
{
    /// <summary>The kubeconfig text selecting <paramref name="context"/> with <paramref name="ns"/> (null: its own default).</summary>
    public static string Content(KubeContext context, string? ns)
    {
        var lines = new List<string>
        {
            "# written by KubePilot for one terminal: selects a context and namespace; no credentials (they stay in your kubeconfig)",
            "apiVersion: v1",
            "kind: Config",
            $"current-context: {Quote(context.Name)}",
            "contexts:",
            $"- name: {Quote(context.Name)}",
            "  context:"
        };
        if (context.ClusterName is not null) lines.Add($"    cluster: {Quote(context.ClusterName)}");
        if (context.UserName is not null) lines.Add($"    user: {Quote(context.UserName)}");
        if ((ns ?? context.Namespace) is { Length: > 0 } namespaceName) lines.Add($"    namespace: {Quote(namespaceName)}");
        return string.Join("\n", lines) + "\n";
    }

    /// <summary>Writes the file under <paramref name="folder"/> and returns its path.</summary>
    public static string Write(string folder, KubeContext context, string? ns)
    {
        Directory.CreateDirectory(folder);
        var safeName = string.Concat(context.Name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));
        var path = Path.Combine(folder, $"{safeName}.yaml");
        File.WriteAllText(path, Content(context, ns));
        return path;
    }

    /// <summary>KUBECONFIG for the terminal: the selector file first, then the user's own files.</summary>
    public static string KubeconfigVariable(string selectorFile, IReadOnlyList<string> userFiles) =>
        string.Join(Path.PathSeparator, new[] { selectorFile }.Concat(userFiles));

    // a YAML double-quoted string, so names with ':' or '@' (common in cloud contexts) stay intact
    private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
