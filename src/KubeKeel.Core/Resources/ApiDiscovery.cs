using System.Collections.Concurrent;
using System.Text.Json;
using KubeKeel.Api;
using KubeKeel.Clusters;

namespace KubeKeel.Resources;

/// <summary>The resource types a cluster serves, plus any API groups that couldn't be discovered.</summary>
public sealed record DiscoveryResult(IReadOnlyList<ResourceType> Types, IReadOnlyList<DiscoveryError> Errors)
{
    public ResourceType? Find(string routeGroup, string version, string plural) =>
        Types.FirstOrDefault(t => t.Matches(routeGroup, version, plural));

    /// <summary>
    /// Finds the type for an object reference (e.g. an ownerReference's apiVersion "apps/v1" + kind "ReplicaSet").
    /// Falls back to the same group at another version, since discovery only lists each group's preferred one.
    /// </summary>
    public ResourceType? FindKind(string? apiVersion, string? kind)
    {
        if (string.IsNullOrEmpty(apiVersion) || string.IsNullOrEmpty(kind))
        {
            return null;
        }

        var slash = apiVersion.IndexOf('/');
        var group = slash < 0 ? string.Empty : apiVersion[..slash];
        var version = slash < 0 ? apiVersion : apiVersion[(slash + 1)..];

        return Types.FirstOrDefault(t => t.Group == group && t.Version == version && t.Kind == kind)
               ?? Types.FirstOrDefault(t => t.Group == group && t.Kind == kind);
    }
}

/// <param name="GroupVersion">The group/version that failed, e.g. "metrics.k8s.io/v1beta1".</param>
public sealed record DiscoveryError(string GroupVersion, string Message);

public interface IApiDiscovery
{
    /// <summary>Discovers (once, then cached) the resource types served by a context's cluster.</summary>
    Task<DiscoveryResult> GetAsync(string contextName, bool refresh = false, CancellationToken cancellationToken = default);

    /// <summary>Raised with the context name after a refresh produced a new result.</summary>
    event EventHandler<string>? Refreshed;
}

/// <summary>
/// Discovers resource types via /api and /apis, using each group's preferred version. Subresources
/// (e.g. pods/log) are skipped. A group that fails (commonly an unavailable aggregated API such as
/// metrics.k8s.io) is reported in <see cref="DiscoveryResult.Errors"/> rather than failing discovery.
/// </summary>
public sealed class ApiDiscovery : IApiDiscovery
{
    private readonly Func<string, IKubeApi> _apiFor;
    private readonly ConcurrentDictionary<string, Lazy<Task<DiscoveryResult>>> _cache = new(StringComparer.Ordinal);

    public ApiDiscovery(IClusterManager clusterManager)
        : this(context => clusterManager.GetConnection(context).Api)
    {
        // a redefined or removed context may serve different types
        clusterManager.ContextsChanged += (_, _) => _cache.Clear();
    }

    public ApiDiscovery(Func<string, IKubeApi> apiFor) => _apiFor = apiFor;

    public event EventHandler<string>? Refreshed;

    public async Task<DiscoveryResult> GetAsync(string contextName, bool refresh = false, CancellationToken cancellationToken = default)
    {
        if (refresh)
        {
            _cache.TryRemove(contextName, out _);
        }

        // off the caller's thread: opening a connection can be slow (an exec auth plugin, an unreachable host), and
        // the caller is usually the UI
        var entry = _cache.GetOrAdd(contextName, name => new Lazy<Task<DiscoveryResult>>(() => Task.Run(() => DiscoverAsync(_apiFor(name)))));
        try
        {
            var result = await entry.Value.WaitAsync(cancellationToken);
            if (refresh)
            {
                Refreshed?.Invoke(this, contextName);
            }

            return result;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // don't cache a failed discovery (e.g. cluster unreachable); the next call retries
            _cache.TryRemove(new KeyValuePair<string, Lazy<Task<DiscoveryResult>>>(contextName, entry));
            throw;
        }
    }

    private static async Task<DiscoveryResult> DiscoverAsync(IKubeApi api)
    {
        // core group first: if this fails the cluster is unusable, so let the exception propagate
        var core = await api.GetAsync("/api/v1");
        var types = new List<ResourceType>(ParseResourceList(core, group: string.Empty, version: "v1"));
        var errors = new List<DiscoveryError>();

        var groups = await api.GetAsync("/apis");
        var preferred = groups.TryGetProperty("groups", out var list)
            ? list.EnumerateArray()
                .Select(g => (
                    Group: g.GetProperty("name").GetString()!,
                    Version: g.TryGetProperty("preferredVersion", out var pv) ? pv.GetProperty("version").GetString() : null))
                .Where(g => g.Version is not null)
                .ToList()
            : [];

        var results = await Task.WhenAll(preferred.Select(async g =>
        {
            var groupVersion = $"{g.Group}/{g.Version}";
            try
            {
                var resources = await api.GetAsync($"/apis/{groupVersion}");
                return (Types: ParseResourceList(resources, g.Group, g.Version!).ToList(), Error: (DiscoveryError?)null);
            }
            catch (Exception e)
            {
                return (Types: new List<ResourceType>(), Error: new DiscoveryError(groupVersion, e.Message));
            }
        }));

        foreach (var (groupTypes, error) in results)
        {
            types.AddRange(groupTypes);
            if (error is not null)
            {
                errors.Add(error);
            }
        }

        return new DiscoveryResult(types, errors);
    }

    internal static IEnumerable<ResourceType> ParseResourceList(JsonElement list, string group, string version)
    {
        if (!list.TryGetProperty("resources", out var resources))
        {
            yield break;
        }

        foreach (var resource in resources.EnumerateArray())
        {
            var name = resource.GetProperty("name").GetString();
            if (string.IsNullOrEmpty(name) || name.Contains('/'))
            {
                continue; // subresource such as pods/log or deployments/scale
            }

            yield return new ResourceType
            {
                Group = group,
                Version = version,
                Kind = resource.TryGetProperty("kind", out var kind) ? kind.GetString() ?? name : name,
                Plural = name,
                Singular = resource.TryGetProperty("singularName", out var singular) ? NullIfEmpty(singular.GetString()) : null,
                Namespaced = resource.TryGetProperty("namespaced", out var ns) && ns.GetBoolean(),
                Verbs = Strings(resource, "verbs"),
                ShortNames = Strings(resource, "shortNames"),
                Categories = Strings(resource, "categories")
            };
        }
    }

    private static IReadOnlyList<string> Strings(JsonElement element, string property) =>
        element.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Select(v => v.GetString()).OfType<string>().ToList()
            : [];

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
