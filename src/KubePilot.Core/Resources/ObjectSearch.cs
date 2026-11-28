using System.Runtime.CompilerServices;
using System.Text.Json;
using KubePilot.Api;

namespace KubePilot.Resources;

/// <summary>An object found by <see cref="ObjectSearch"/>.</summary>
public sealed record SearchHit(ResourceType Type, string Name, string? Namespace, DateTimeOffset? Created)
{
    public string Key => KubeObject.KeyFor(Namespace, Name);
}

/// <summary>The objects of one type, as loaded for searching (or why they couldn't be).</summary>
public sealed record SearchIndexPart(ResourceType Type, IReadOnlyList<SearchHit> Items, bool Truncated, string? Error);

/// <summary>
/// Finds objects by name across every listable type. Each type's names are loaded once (metadata only, in
/// parallel), then queries are matched locally, so typing doesn't hit the API server.
/// </summary>
public static class ObjectSearch
{
    /// <summary>Per type; beyond this the type is marked truncated (keeps a huge cluster from stalling the index).</summary>
    public const int MaxPerType = 2000;

    private const int PageSize = 500;

    // events are noise for a name search, metrics are polled snapshots, componentstatuses is deprecated
    private static readonly HashSet<string> SkippedGroups = ["metrics.k8s.io", "events.k8s.io"];
    private static readonly HashSet<string> SkippedCore = ["events", "componentstatuses", "bindings"];

    public static IReadOnlyList<ResourceType> SearchableTypes(DiscoveryResult discovery) =>
        discovery.Types
            .Where(t => t.CanList && !SkippedGroups.Contains(t.Group) && !(t.IsCore && SkippedCore.Contains(t.Plural)))
            .ToList();

    /// <summary>
    /// Loads the names of every type (in <paramref name="ns"/> for namespaced types; cluster-scoped types always),
    /// yielding each type as it completes. Failures (e.g. RBAC forbids listing a type) are reported per type.
    /// </summary>
    public static async IAsyncEnumerable<SearchIndexPart> LoadAsync(IKubeApi api, IReadOnlyList<ResourceType> types, string? ns,
        int parallelism = 8, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var throttle = new SemaphoreSlim(parallelism);
        var pending = types.Select(async type =>
        {
            await throttle.WaitAsync(cancellationToken);
            try
            {
                return await LoadTypeAsync(api, type, ns, cancellationToken);
            }
            finally
            {
                throttle.Release();
            }
        }).ToList();

        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending);
            pending.Remove(done);
            yield return await done;
        }
    }

    private static async Task<SearchIndexPart> LoadTypeAsync(IKubeApi api, ResourceType type, string? ns, CancellationToken cancellationToken)
    {
        var items = new List<SearchHit>();
        string? token = null;
        try
        {
            do
            {
                var query = $"?limit={PageSize}" + (token is null ? "" : $"&continue={Uri.EscapeDataString(token)}");
                var page = await api.GetMetadataListAsync(type.ListPath(type.Namespaced ? ns : null) + query, cancellationToken);
                if (page.TryGetProperty("items", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    items.AddRange(list.EnumerateArray().Select(e => Hit(type, e)).OfType<SearchHit>());
                }

                token = page.TryGetProperty("metadata", out var meta) && meta.TryGetProperty("continue", out var c) ? c.GetString() : null;
            } while (!string.IsNullOrEmpty(token) && items.Count < MaxPerType);

            return new SearchIndexPart(type, items, Truncated: !string.IsNullOrEmpty(token), Error: null);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            return new SearchIndexPart(type, items, Truncated: false, Error: e.Message);
        }
    }

    private static SearchHit? Hit(ResourceType type, JsonElement item)
    {
        if (!item.TryGetProperty("metadata", out var meta) || !meta.TryGetProperty("name", out var name) || name.GetString() is not { } n)
        {
            return null;
        }

        var itemNs = meta.TryGetProperty("namespace", out var nsElement) ? nsElement.GetString() : null;
        DateTimeOffset? created = meta.TryGetProperty("creationTimestamp", out var ts) && DateTimeOffset.TryParse(ts.GetString(), out var t) ? t : null;
        return new SearchHit(type, n, itemNs, created);
    }

    /// <summary>
    /// Matches a query against loaded objects. Each space-separated term must match: either the object's kind
    /// (kind, plural, singular or a short name, e.g. "deploy") or a substring of its name. "deploy web" finds
    /// Deployments whose name contains "web"; "web api" finds names containing both.
    /// </summary>
    public static IEnumerable<SearchHit> Match(IEnumerable<SearchHit> items, string query)
    {
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0)
        {
            return [];
        }

        return items.Where(hit => terms.All(term => IsKind(hit.Type, term) || hit.Name.Contains(term, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Orders hits so exact names come first, then names starting with the text, then by kind and name.</summary>
    public static IEnumerable<SearchHit> Rank(IEnumerable<SearchHit> hits, string query)
    {
        var nameTerms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int Score(SearchHit hit) =>
            nameTerms.Any(t => hit.Name.Equals(t, StringComparison.OrdinalIgnoreCase)) ? 0
            : nameTerms.Any(t => hit.Name.StartsWith(t, StringComparison.OrdinalIgnoreCase)) ? 1
            : 2;

        return hits.OrderBy(Score).ThenBy(h => h.Type.Kind, StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ThenBy(h => h.Namespace, StringComparer.Ordinal);
    }

    public static bool IsKind(ResourceType type, string term) =>
        type.Kind.Equals(term, StringComparison.OrdinalIgnoreCase) ||
        type.Plural.Equals(term, StringComparison.OrdinalIgnoreCase) ||
        (type.Singular?.Equals(term, StringComparison.OrdinalIgnoreCase) ?? false) ||
        type.ShortNames.Any(s => s.Equals(term, StringComparison.OrdinalIgnoreCase));
}
