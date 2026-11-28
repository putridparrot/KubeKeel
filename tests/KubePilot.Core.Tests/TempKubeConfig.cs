namespace KubePilot.Core.Tests;

/// <summary>
/// A throwaway directory for writing kubeconfig files in tests.
/// </summary>
internal sealed class TempKubeConfig : IDisposable
{
    public string Directory { get; } = Path.Combine(Path.GetTempPath(), "kubepilot-tests", Guid.NewGuid().ToString("N"));

    public TempKubeConfig() => System.IO.Directory.CreateDirectory(Directory);

    public string Write(string fileName, string yaml)
    {
        var path = Path.Combine(Directory, fileName);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, yaml);
        return path;
    }

    /// <summary>
    /// A minimal kubeconfig with one context/cluster/user, using a token (no certificates needed).
    /// Port 1 is used so any accidental request fails fast with "connection refused".
    /// </summary>
    public static string SingleContext(
        string context,
        string cluster,
        string user,
        string server = "https://127.0.0.1:1",
        string? ns = null,
        string token = "token",
        bool setCurrent = true) => $"""
        apiVersion: v1
        kind: Config
        {(setCurrent ? $"current-context: {context}" : "")}
        clusters:
        - name: {cluster}
          cluster:
            server: {server}
            insecure-skip-tls-verify: true
        contexts:
        - name: {context}
          context:
            cluster: {cluster}
            user: {user}
            {(ns is null ? "" : $"namespace: {ns}")}
        users:
        - name: {user}
          user:
            token: {token}
        """;

    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }
}
