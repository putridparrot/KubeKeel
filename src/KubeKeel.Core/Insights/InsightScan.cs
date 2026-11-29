using System.Text.Json;
using KubeKeel.Api;
using KubeKeel.Metrics;
using KubeKeel.Resources;

namespace KubeKeel.Insights;

/// <param name="Objects">Everything listed, of the kinds the rules need.</param>
/// <param name="Types">The resource type each kind was listed as (for links).</param>
/// <param name="Problems">Kinds that couldn't be listed (RBAC, say) or were cut short; their rules may miss things.</param>
public sealed record InsightScanResult(
    IReadOnlyList<KubeObject> Objects,
    IReadOnlyDictionary<string, ResourceType> Types,
    IReadOnlyDictionary<string, KubeObject> PodMetrics,
    IReadOnlyList<(string Kind, string Problem)> Problems,
    DateTimeOffset At);

/// <summary>Lists what a set of rules needs, once: insights are a snapshot, not a watch.</summary>
public static class InsightScan
{
    /// <summary>Per kind; beyond this the kind is reported as cut short.</summary>
    public const int MaxPerKind = 5000;

    private const int PageSize = 500;

    /// <summary>The kinds the rules look at.</summary>
    public static IReadOnlyList<string> KindsFor(IEnumerable<InsightRule> rules) =>
        rules.SelectMany(r => r.Analyzer is { } a ? InsightAnalyzers.Get(a).Kinds : r.AppliesTo).Distinct().Order(StringComparer.Ordinal).ToList();

    /// <summary>The listable type for a kind ("Deployment", or "Deployment.apps" to pick a group).</summary>
    public static ResourceType? TypeFor(DiscoveryResult discovery, string kind)
    {
        var (name, group) = kind.IndexOf('.') is > 0 and var dot ? (kind[..dot], kind[(dot + 1)..]) : (kind, null);
        return discovery.Types
            .Where(t => t.CanList && t.Kind == name && (group is null || t.Group == group))
            .OrderBy(t => t.IsCore ? 0 : t.Group.EndsWith(".k8s.io", StringComparison.Ordinal) || !t.Group.Contains('.') ? 1 : 2) // built-in groups before CRDs of the same kind
            .FirstOrDefault();
    }

    public static async Task<InsightScanResult> RunAsync(IKubeApi api, DiscoveryResult discovery, IEnumerable<InsightRule> rules, string? ns,
        IProgress<string>? progress = null, DateTimeOffset? now = null, CancellationToken cancellationToken = default)
    {
        var kinds = KindsFor(rules);
        var types = new Dictionary<string, ResourceType>();
        var problems = new List<(string, string)>();
        foreach (var kind in kinds)
        {
            if (TypeFor(discovery, kind) is { } type)
            {
                types[kind] = type;
            }
            else
            {
                problems.Add((kind, "not served by this cluster"));
            }
        }

        var done = 0;
        var lists = await Task.WhenAll(types.Select(async pair =>
        {
            var (items, problem) = await ListAsync(api, pair.Value, ns, cancellationToken);
            progress?.Report($"Listed {Interlocked.Increment(ref done)} of {types.Count} kinds…");
            return (Kind: pair.Key, Items: items, Problem: problem);
        }));

        var objects = new List<KubeObject>();
        foreach (var list in lists)
        {
            objects.AddRange(list.Items);
            if (list.Problem is not null)
            {
                problems.Add((list.Kind, list.Problem));
            }
        }

        // a namespace scan sees its own Namespace only (Namespaces are cluster-scoped, so they're all listed)
        if (ns is not null)
        {
            objects.RemoveAll(o => o.Kind == "Namespace" && o.Name != ns);
        }

        var metrics = new Dictionary<string, KubeObject>();
        if (discovery.Types.FirstOrDefault(t => t.Group == ResourceMetrics.Group && t.Plural == "pods") is { } metricsType)
        {
            var (items, _) = await ListAsync(api, metricsType, ns, cancellationToken); // no metrics: those rules just say nothing
            foreach (var item in items)
            {
                metrics[item.Key] = item;
            }
        }

        return new InsightScanResult(objects, types, metrics, problems.OrderBy(p => p.Item1).ToList(), now ?? DateTimeOffset.UtcNow);
    }

    private static async Task<(List<KubeObject> Items, string? Problem)> ListAsync(IKubeApi api, ResourceType type, string? ns, CancellationToken cancellationToken)
    {
        var items = new List<KubeObject>();
        string? token = null;
        try
        {
            do
            {
                var query = $"?limit={PageSize}" + (token is null ? "" : $"&continue={Uri.EscapeDataString(token)}");
                var page = await api.GetAsync(type.ListPath(type.Namespaced ? ns : null) + query, cancellationToken);
                if (page.TryGetProperty("items", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    items.AddRange(list.EnumerateArray().Select(e => new KubeObject(e.Clone(), type.Kind, type.GroupVersion)));
                }

                token = page.TryGetProperty("metadata", out var meta) && meta.TryGetProperty("continue", out var c) ? c.GetString() : null;
            } while (!string.IsNullOrEmpty(token) && items.Count < MaxPerKind);

            return (items, string.IsNullOrEmpty(token) ? null : $"only the first {items.Count:N0} were checked");
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            return (items, e is KubeApiException { IsDenied: true } ? "you're not allowed to list them" : e.Message);
        }
    }

    /// <summary>The namespace a finding is in (a Namespace object counts as in itself); null for cluster-scoped ones.</summary>
    public static string? NamespaceOf(InsightFinding finding) =>
        finding.Object.Namespace ?? (finding.Object.Kind == "Namespace" ? finding.Object.Name : null);

    /// <summary>kube-system and the like: add-ons there often need privileges by design, so they're hidden by default.</summary>
    public static bool IsSystemNamespace(string? ns) =>
        ns is not null && (ns.StartsWith("kube-", StringComparison.Ordinal) || ns.EndsWith("-system", StringComparison.Ordinal)
                           || ns is "tigera-operator" or "local-path-storage");
}
