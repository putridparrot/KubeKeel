using k8s;
using k8s.KubeConfigModels;

namespace KubeKeel.Clusters;

/// <summary>
/// The result of loading one or more kubeconfig files.
/// </summary>
/// <param name="Configuration">The merged configuration (empty when nothing could be loaded).</param>
/// <param name="Contexts">The merged contexts, flattened, in merge order.</param>
/// <param name="Files">The files that were loaded successfully, in merge order.</param>
/// <param name="Errors">Files that exist but could not be read, with the reason.</param>
public sealed record KubeConfigLoadResult(
    K8SConfiguration Configuration,
    IReadOnlyList<KubeContext> Contexts,
    IReadOnlyList<string> Files,
    IReadOnlyList<KubeConfigLoadError> Errors);

public sealed record KubeConfigLoadError(string File, string Message);

/// <summary>
/// Loads kubeconfig files and merges them using kubectl's rules: files are read in order, the first
/// definition of a named context/cluster/user wins, and current-context comes from the first file that sets it.
/// </summary>
public static class KubeConfigLoader
{
    /// <summary>
    /// The files kubectl would use: the KUBECONFIG environment variable (a path-separator list) when set,
    /// otherwise ~/.kube/config.
    /// </summary>
    public static IReadOnlyList<string> DefaultPaths()
    {
        var env = Environment.GetEnvironmentVariable("KUBECONFIG");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        return [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kube", "config")];
    }

    /// <summary>
    /// The kubeconfig files in KubeKeel's own folder (clusters added in the app), sorted by name. They're merged after
    /// the user's files, so on a name clash the user's own definition wins, as with kubectl.
    /// </summary>
    public static IReadOnlyList<string> FolderPaths(string? folder)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateFiles(folder, "*.yaml").Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // names a kubeconfig is usually saved under: config, foo.yaml, foo.kubeconfig...
    private static readonly HashSet<string> KubeConfigExtensions = new(StringComparer.OrdinalIgnoreCase)
        { "", ".yaml", ".yml", ".conf", ".config", ".kubeconfig", ".kubeconf" };

    private const long MaxKubeConfigSize = 1024 * 1024;

    /// <summary>
    /// The kubeconfig files in a folder the user picked to watch (Lens's "sync folders"), sorted by name: files with a
    /// kubeconfig-like name (config, *.yaml, *.kubeconfig...) that have contexts. Other files (notes, scripts, a
    /// hidden .DS_Store) are skipped rather than reported as broken kubeconfigs. Not recursive.
    /// </summary>
    public static IReadOnlyList<string> WatchedFolderPaths(string folder)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            return [];
        }

        try
        {
            return new DirectoryInfo(folder).EnumerateFiles()
                .Where(f => !f.Name.StartsWith('.') && KubeConfigExtensions.Contains(f.Extension) && f.Length is > 0 and <= MaxKubeConfigSize)
                .Where(f => LooksLikeKubeConfig(f.FullName))
                .Select(f => f.FullName)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool LooksLikeKubeConfig(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            return text.Contains("contexts:", StringComparison.Ordinal) && text.Contains("clusters:", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static KubeConfigLoadResult Load(IEnumerable<string> paths)
    {
        var contexts = new List<Context>();
        var clusters = new List<Cluster>();
        var users = new List<User>();
        var contextSources = new Dictionary<string, string>(StringComparer.Ordinal);
        string? currentContext = null;
        var loaded = new List<string>();
        var errors = new List<KubeConfigLoadError>();

        foreach (var path in paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path))
            {
                continue; // kubectl silently ignores missing files in KUBECONFIG
            }

            K8SConfiguration config;
            try
            {
                config = KubernetesClientConfiguration.LoadKubeConfig(new FileInfo(path), useRelativePaths: false);
            }
            catch (Exception e)
            {
                errors.Add(new KubeConfigLoadError(path, e.Message));
                continue;
            }

            loaded.Add(path);
            var baseDirectory = Path.GetDirectoryName(path)!;

            if (string.IsNullOrEmpty(currentContext) && !string.IsNullOrEmpty(config.CurrentContext))
            {
                currentContext = config.CurrentContext;
            }

            foreach (var context in config.Contexts ?? [])
            {
                if (context.Name is not null && contextSources.TryAdd(context.Name, path))
                {
                    contexts.Add(context);
                }
            }

            foreach (var cluster in config.Clusters ?? [])
            {
                if (cluster.Name is not null && clusters.All(c => c.Name != cluster.Name))
                {
                    ResolveRelativePaths(cluster, baseDirectory);
                    clusters.Add(cluster);
                }
            }

            foreach (var user in config.Users ?? [])
            {
                if (user.Name is not null && users.All(u => u.Name != user.Name))
                {
                    ResolveRelativePaths(user, baseDirectory);
                    users.Add(user);
                }
            }
        }

        var merged = new K8SConfiguration
        {
            ApiVersion = "v1",
            Kind = "Config",
            CurrentContext = currentContext,
            Contexts = contexts,
            Clusters = clusters,
            Users = users
        };

        return new KubeConfigLoadResult(merged, GetContexts(merged, contextSources), loaded, errors);
    }

    /// <summary>
    /// Flattens the contexts of a (merged) configuration.
    /// </summary>
    public static IReadOnlyList<KubeContext> GetContexts(K8SConfiguration configuration, IReadOnlyDictionary<string, string>? sources = null)
    {
        return (configuration.Contexts ?? [])
            .Where(c => c.Name is not null)
            .Select(c =>
            {
                var details = c.ContextDetails;
                var cluster = (configuration.Clusters ?? []).FirstOrDefault(cl => cl.Name == details?.Cluster);
                return new KubeContext(
                    c.Name,
                    details?.Cluster,
                    cluster?.ClusterEndpoint?.Server,
                    details?.User,
                    string.IsNullOrEmpty(details?.Namespace) ? null : details.Namespace,
                    sources?.GetValueOrDefault(c.Name));
            })
            .ToList();
    }

    // Relative certificate/key paths are relative to the kubeconfig file they appear in. Resolve them
    // before merging, because after merging there is no single file to be relative to.
    private static void ResolveRelativePaths(Cluster cluster, string baseDirectory)
    {
        if (cluster.ClusterEndpoint is { } endpoint)
        {
            endpoint.CertificateAuthority = MakeAbsolute(endpoint.CertificateAuthority, baseDirectory);
        }
    }

    private static void ResolveRelativePaths(User user, string baseDirectory)
    {
        if (user.UserCredentials is { } credentials)
        {
            credentials.ClientCertificate = MakeAbsolute(credentials.ClientCertificate, baseDirectory);
            credentials.ClientKey = MakeAbsolute(credentials.ClientKey, baseDirectory);
        }
    }

    private static string? MakeAbsolute(string? path, string baseDirectory) =>
        string.IsNullOrEmpty(path) || Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(baseDirectory, path));
}
