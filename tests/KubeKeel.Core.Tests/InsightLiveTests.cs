using KubeKeel.Clusters;
using KubeKeel.Insights;
using KubeKeel.Metrics;
using KubeKeel.Resources;
using Xunit.Abstractions;

namespace KubeKeel.Core.Tests;

/// <summary>
/// A scan of a real cluster with the built-in rules: skipped unless KUBEKEEL_LIVE_INSIGHTS names a context. Read-only.
/// Its Prometheus (found as the Metrics tabs find it) gives the efficiency rules their use over time.
/// </summary>
public class InsightLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task BuiltInRules_ScanARealCluster()
    {
        if (Environment.GetEnvironmentVariable("KUBEKEEL_LIVE_INSIGHTS") is not { Length: > 0 } context)
        {
            return;
        }

        using var manager = new ClusterManager();
        var api = manager.GetConnection(context).Api;
        var discovery = await new ApiDiscovery(_ => api).GetAsync(context);
        var rules = InsightRules.Load(null).Rules;
        var prometheus = new PrometheusMetrics(_ => api, _ => null);

        var ns = Environment.GetEnvironmentVariable("KUBEKEEL_LIVE_NAMESPACE") is { Length: > 0 } only ? only : null;
        var scan = await InsightScan.RunAsync(api, discovery, rules, ns, prometheus: token => prometheus.EndpointAsync(context, token));
        var findings = InsightEngine.Evaluate(rules, scan.Input());

        output.WriteLine($"{scan.Objects.Count} objects, {scan.PodMetrics.Count} pod metrics, {findings.Count} findings");
        output.WriteLine(scan.Usage is { } usage
            ? $"use over {usage.Window.TotalDays} days from {usage.Source}: {usage.Containers.Count} series ({usage.Containers.Count(c => c.WholePod)} whole pods)"
            : $"no use over time: {scan.UsageProblem}");
        foreach (var (kind, problem) in scan.Problems)
        {
            output.WriteLine($"  problem: {kind}: {problem}");
        }

        foreach (var f in findings.OrderByDescending(f => f.Severity).ThenBy(f => f.Rule.Id))
        {
            output.WriteLine($"  {f.Severity,-8} {f.Rule.Id,-24} {f.Object.Kind}/{InsightScan.NamespaceOf(f)}/{f.Object.Name} [{f.Part}] {f.Message}");
            if (f.Rule.Category == InsightCategory.Efficiency)
            {
                foreach (var e in f.Evidence)
                {
                    output.WriteLine($"             {e.Label}: {e.Value}");
                }
            }
        }

        Assert.Contains(scan.Objects, o => o.Kind == "Pod");
        Assert.DoesNotContain(scan.Problems, p => p.Kind is "Pod" or "Deployment");
    }
}
