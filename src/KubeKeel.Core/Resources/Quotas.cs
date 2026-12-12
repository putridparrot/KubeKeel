using System.Globalization;
using System.Text.Json;
using KubeKeel.Insights;
using KubeKeel.Metrics;

namespace KubeKeel.Resources;

/// <summary>One resource a ResourceQuota caps: what's used of it, of how much.</summary>
/// <param name="Resource">As the quota names it ("requests.cpu", "count/deployments.apps").</param>
/// <param name="Name">In words ("CPU requests", "Deployments").</param>
/// <param name="Share">Used as a share of the hard limit; null when it can't be worked out (no status yet).</param>
public sealed record QuotaUsage(string Resource, string Name, string Hard, string? Used, decimal? Share)
{
    /// <summary>Close to (<see cref="InsightAnalyzers.NearLimit"/>) or at the limit: what's new that needs it is refused once it's full.</summary>
    public QuotaLevel Level => Share switch
    {
        >= 1m => QuotaLevel.Full,
        >= InsightAnalyzers.NearLimit => QuotaLevel.Near,
        _ => QuotaLevel.Ok
    };
}

public enum QuotaLevel { Ok, Near, Full }

/// <summary>One resource of one kind of LimitRange item: the defaults it fills in, and the bounds it enforces.</summary>
/// <param name="Type">Container, Pod or PersistentVolumeClaim.</param>
public sealed record LimitLine(string Type, string Resource, string? DefaultRequest, string? Default, string? Min, string? Max, string? MaxRatio);

/// <summary>
/// ResourceQuotas and LimitRanges read for people: a quota's use against its limits (and the scopes that narrow what
/// it counts), a LimitRange's defaults and bounds per container, pod or claim.
/// </summary>
public static class Quotas
{
    /// <summary>
    /// What the quota caps, in the order it lists them: used and hard from its status (the API server's count), or
    /// the hard limits from its spec until that's filled in.
    /// </summary>
    public static IReadOnlyList<QuotaUsage> Lines(KubeObject quota)
    {
        var hard = Map(quota.Get("status", "hard")) is { Count: > 0 } counted ? counted : Map(quota.Get("spec", "hard"));
        var used = Map(quota.Get("status", "used"));
        return hard.Select(pair =>
        {
            var usedText = used.GetValueOrDefault(pair.Key);
            var max = ResourceMetrics.Parse(pair.Value);
            var now = ResourceMetrics.Parse(usedText);
            decimal? share = max is > 0 && now is { } n ? n / max : max == 0 && now is { } z ? (z > 0 ? 2 : 1) : null; // a 0 limit: none allowed, so it's full
            return new QuotaUsage(pair.Key, Describe(pair.Key), Format(pair.Key, pair.Value), usedText is null ? null : Format(pair.Key, usedText), share);
        }).ToList();
    }

    /// <summary>What narrows the pods it counts (spec.scopes, spec.scopeSelector), in words; empty when it counts everything.</summary>
    public static IReadOnlyList<string> Scopes(KubeObject quota)
    {
        var scopes = quota.GetArray("spec", "scopes").Select(s => s.GetString()).OfType<string>().Select(ScopeText).ToList();
        foreach (var expression in quota.GetArray("spec", "scopeSelector", "matchExpressions"))
        {
            var scope = Str(expression, "scopeName") ?? "?";
            var op = Str(expression, "operator") ?? "?";
            var values = expression.TryGetProperty("values", out var v) && v.ValueKind == JsonValueKind.Array
                ? string.Join(", ", v.EnumerateArray().Select(x => x.GetString()))
                : "";
            scopes.Add(op switch
            {
                "Exists" => ScopeText(scope),
                "DoesNotExist" => $"Not: {ScopeText(scope)}",
                "In" when scope == "PriorityClass" => $"Pods of priority class {values}",
                "NotIn" when scope == "PriorityClass" => $"Pods of any priority class but {values}",
                _ => $"{scope} {op} {values}".TrimEnd()
            });
        }

        return scopes;
    }

    private static string ScopeText(string scope) => scope switch
    {
        "Terminating" => "Pods with a deadline (activeDeadlineSeconds): Jobs and the like",
        "NotTerminating" => "Pods without a deadline (activeDeadlineSeconds): long-running ones",
        "BestEffort" => "BestEffort pods only (no requests or limits): counts pods, not CPU or memory",
        "NotBestEffort" => "Pods with requests or limits (not BestEffort)",
        "PriorityClass" => "Pods with a priority class",
        "CrossNamespacePodAffinity" => "Pods with affinity to pods in other namespaces",
        _ => scope
    };

    /// <summary>A LimitRange's items, a line per type and resource: defaults first (what a container without its own gets), then bounds.</summary>
    public static IReadOnlyList<LimitLine> Limits(KubeObject limitRange)
    {
        var lines = new List<LimitLine>();
        foreach (var item in limitRange.GetArray("spec", "limits"))
        {
            var type = Str(item, "type") ?? "?";
            var parts = new[] { "defaultRequest", "default", "min", "max", "maxLimitRequestRatio" }
                .ToDictionary(p => p, p => Map(item.TryGetProperty(p, out var m) ? m : null));
            var resources = parts.Values.SelectMany(m => m.Keys).Distinct().OrderBy(r => r == "cpu" ? 0 : r == "memory" ? 1 : 2).ThenBy(r => r, StringComparer.Ordinal);
            foreach (var resource in resources)
            {
                string? Value(string part) => parts[part].GetValueOrDefault(resource) is { } text ? Format(resource, text) : null;
                lines.Add(new LimitLine(type, resource, Value("defaultRequest"), Value("default"), Value("min"), Value("max"),
                    parts["maxLimitRequestRatio"].GetValueOrDefault(resource)));
            }
        }

        return lines;
    }

    /// <summary>A quota's resource name in words; the name as given when it's one we don't know (an extended resource).</summary>
    public static string Describe(string resource)
    {
        if (resource.StartsWith("count/", StringComparison.Ordinal))
        {
            var kind = resource[6..].Split('.')[0];
            return kind.Length == 0 ? resource : char.ToUpperInvariant(kind[0]) + kind[1..] + " (count)";
        }

        // <class>.storageclass.storage.k8s.io/requests.storage and /persistentvolumeclaims
        const string StorageClass = ".storageclass.storage.k8s.io/";
        if (resource.IndexOf(StorageClass, StringComparison.Ordinal) is > 0 and var at)
        {
            var storageClass = resource[..at];
            return resource[(at + StorageClass.Length)..] switch
            {
                "requests.storage" => $"Storage requested in {storageClass}",
                "persistentvolumeclaims" => $"Volume claims in {storageClass}",
                var other => $"{other} in {storageClass}"
            };
        }

        return resource switch
        {
            "cpu" or "requests.cpu" => "CPU requests",
            "limits.cpu" => "CPU limits",
            "memory" or "requests.memory" => "Memory requests",
            "limits.memory" => "Memory limits",
            "requests.ephemeral-storage" or "ephemeral-storage" => "Local storage requests",
            "limits.ephemeral-storage" => "Local storage limits",
            "requests.storage" => "Storage requested",
            "pods" => "Pods",
            "services" => "Services",
            "services.loadbalancers" => "LoadBalancer services",
            "services.nodeports" => "NodePort services",
            "persistentvolumeclaims" => "Volume claims",
            "configmaps" => "ConfigMaps",
            "secrets" => "Secrets",
            "replicationcontrollers" => "ReplicationControllers",
            "resourcequotas" => "ResourceQuotas",
            _ => resource
        };
    }

    /// <summary>A quantity as people read it: CPU in cores or millicores, memory and storage in Mi/Gi, counts as they are.</summary>
    public static string Format(string resource, string quantity)
    {
        var name = resource.Contains('/') ? resource[(resource.LastIndexOf('/') + 1)..] : resource;
        if (ResourceMetrics.Parse(quantity) is not { } value)
        {
            return quantity;
        }

        return name.EndsWith("cpu", StringComparison.Ordinal) ? ResourceMetrics.FormatCpu(value)
            : name.EndsWith("memory", StringComparison.Ordinal) || name.EndsWith("storage", StringComparison.Ordinal) ? ResourceMetrics.FormatMemory(value)
            : value.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static Dictionary<string, string> Map(JsonElement? map) =>
        map is { ValueKind: JsonValueKind.Object } m
            ? m.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.GetRawText())
            : [];

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
