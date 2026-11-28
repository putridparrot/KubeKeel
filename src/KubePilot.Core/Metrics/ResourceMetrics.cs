using System.Globalization;
using System.Text.Json;
using k8s.Models;
using KubePilot.Resources;

namespace KubePilot.Metrics;

/// <summary>CPU (in cores) and memory (in bytes). Either may be unknown.</summary>
public readonly record struct Usage(decimal? Cpu, decimal? Memory)
{
    public static Usage operator +(Usage a, Usage b) => new(Add(a.Cpu, b.Cpu), Add(a.Memory, b.Memory));

    private static decimal? Add(decimal? a, decimal? b) => a is null && b is null ? null : (a ?? 0) + (b ?? 0);
}

/// <summary>One container's requests and limits, and its usage when metrics are available.</summary>
public sealed record ContainerResources(string Container, Usage? Used, Usage Requests, Usage Limits)
{
    /// <summary>The share (0–1+) of a limit in use; null when there's no usage or no limit.</summary>
    public static decimal? ShareOf(decimal? used, decimal? limit) => used is not null && limit is > 0 ? used / limit : null;

    public decimal? CpuOfLimit => ShareOf(Used?.Cpu, Limits.Cpu);
    public decimal? MemoryOfLimit => ShareOf(Used?.Memory, Limits.Memory);
}

/// <summary>
/// Reads metrics-server objects (metrics.k8s.io PodMetrics/NodeMetrics) and the requests, limits and allocatable
/// they're compared with, and formats them the way kubectl top does.
/// </summary>
public static class ResourceMetrics
{
    public const string Group = "metrics.k8s.io";

    /// <summary>A Kubernetes quantity ("250m", "1.5", "128Mi", "1e3") as a number; null when absent or invalid.</summary>
    public static decimal? Parse(string? quantity)
    {
        if (string.IsNullOrWhiteSpace(quantity))
        {
            return null;
        }

        try
        {
            return new ResourceQuantity(quantity.Trim()).ToDecimal();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The total usage of a PodMetrics (all containers) or a NodeMetrics.</summary>
    public static Usage UsageOf(KubeObject metrics)
    {
        if (metrics.Kind == "NodeMetrics" || metrics.Get("usage") is not null)
        {
            return UsageIn(metrics.Get("usage"));
        }

        return metrics.GetArray("containers").Aggregate(new Usage(), (sum, c) => sum + UsageIn(Property(c, "usage")));
    }

    /// <summary>Per-container usage of a PodMetrics, by container name.</summary>
    public static IReadOnlyDictionary<string, Usage> ContainerUsage(KubeObject podMetrics) =>
        podMetrics.GetArray("containers")
            .Where(c => Property(c, "name")?.ValueKind == JsonValueKind.String)
            .GroupBy(c => Property(c, "name")!.Value.GetString()!)
            .ToDictionary(g => g.Key, g => UsageIn(Property(g.First(), "usage")));

    /// <summary>The pod's total requests or limits ("requests"/"limits") over its app containers, as kubectl top sums them.</summary>
    /// <remarks>A resource counts only when every container sets it; otherwise the total would understate it.</remarks>
    public static Usage PodResources(KubeObject pod, string which)
    {
        var containers = pod.GetArray("spec", "containers").ToList();
        if (containers.Count == 0)
        {
            return new Usage();
        }

        var values = containers.Select(c => UsageIn(Property(Property(c, "resources"), which))).ToList();
        return new Usage(
            values.All(v => v.Cpu is not null) ? values.Sum(v => v.Cpu) : null,
            values.All(v => v.Memory is not null) ? values.Sum(v => v.Memory) : null);
    }

    /// <summary>
    /// Each app container's requests and limits, with its usage from <paramref name="podMetrics"/> (null when
    /// there are no metrics, or none yet for this container).
    /// </summary>
    public static IReadOnlyList<ContainerResources> Containers(KubeObject pod, KubeObject? podMetrics)
    {
        var usage = podMetrics is null ? new Dictionary<string, Usage>() : ContainerUsage(podMetrics);
        return pod.GetArray("spec", "containers")
            .Where(c => Property(c, "name")?.ValueKind == JsonValueKind.String)
            .Select(c =>
            {
                var name = Property(c, "name")!.Value.GetString()!;
                var resources = Property(c, "resources");
                return new ContainerResources(name,
                    usage.TryGetValue(name, out var used) ? used : null,
                    UsageIn(Property(resources, "requests")),
                    UsageIn(Property(resources, "limits")));
            })
            .ToList();
    }

    /// <summary>A node's allocatable CPU and memory (what pods can use).</summary>
    public static Usage Allocatable(KubeObject node) => UsageIn(node.Get("status", "allocatable"));

    /// <summary>CPU as kubectl top shows it: millicores ("250m"), or cores from 10 up ("12").</summary>
    public static string FormatCpu(decimal cores) =>
        cores >= 10
            ? Math.Round(cores, 1).ToString("0.#", CultureInfo.InvariantCulture)
            : $"{Math.Round(cores * 1000, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)}m";

    /// <summary>Memory in binary units ("512Ki", "128Mi", "1.5Gi").</summary>
    public static string FormatMemory(decimal bytes)
    {
        string[] units = ["", "Ki", "Mi", "Gi", "Ti", "Pi"];
        var value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        var format = unit == 0 || value >= 100 ? "0" : "0.#";
        return value.ToString(format, CultureInfo.InvariantCulture) + units[unit];
    }

    /// <summary>"used / of", or just "used" when there's nothing to compare with.</summary>
    public static string? Describe(decimal? used, decimal? of, Func<decimal, string> format, bool percent = false)
    {
        if (used is null)
        {
            return null;
        }

        if (of is not > 0)
        {
            return format(used.Value);
        }

        return percent
            ? $"{format(used.Value)} ({Math.Round(used.Value / of.Value * 100, MidpointRounding.AwayFromZero):0}%)"
            : $"{format(used.Value)} / {format(of.Value)}";
    }

    /// <summary>
    /// Columns for pods (usage / requests) or nodes (usage and % of allocatable). <paramref name="metricsFor"/>
    /// finds the metrics object for a pod or node by key; null when there are none (yet).
    /// </summary>
    public static IReadOnlyList<ResourceColumn> Columns(ResourceType type, Func<string, KubeObject?> metricsFor)
    {
        if (type is not { Group: "", Kind: "Pod" or "Node" })
        {
            return [];
        }

        var isNode = type.Kind == "Node";
        Usage? Used(KubeObject o) => metricsFor(o.Key) is { } m ? UsageOf(m) : null;
        Usage Reference(KubeObject o) => isNode ? Allocatable(o) : PodResources(o, "requests");

        return
        [
            new ResourceColumn("CPU",
                o => Describe(Used(o)?.Cpu, Reference(o).Cpu, FormatCpu, percent: isNode),
                o => Used(o)?.Cpu ?? -1),
            new ResourceColumn("Memory",
                o => Describe(Used(o)?.Memory, Reference(o).Memory, FormatMemory, percent: isNode),
                o => Used(o)?.Memory ?? -1)
        ];
    }

    /// <summary>Inserts metrics columns before Age (or at the end).</summary>
    public static IReadOnlyList<ResourceColumn> InsertColumns(IReadOnlyList<ResourceColumn> columns, IReadOnlyList<ResourceColumn> metrics)
    {
        if (metrics.Count == 0)
        {
            return columns;
        }

        var list = columns.ToList();
        var age = list.FindIndex(c => c.Title == "Age");
        list.InsertRange(age < 0 ? list.Count : age, metrics);
        return list;
    }

    private static Usage UsageIn(JsonElement? element) =>
        element is { ValueKind: JsonValueKind.Object } e
            ? new Usage(Parse(Text(Property(e, "cpu"))), Parse(Text(Property(e, "memory"))))
            : new Usage();

    private static JsonElement? Property(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(name, out var value) ? value : null;

    private static string? Text(JsonElement? element) => element switch
    {
        { ValueKind: JsonValueKind.String } e => e.GetString(),
        { ValueKind: JsonValueKind.Number } e => e.GetRawText(),
        _ => null
    };
}
