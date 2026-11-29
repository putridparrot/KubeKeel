using KubeKeel.Clusters;
using KubeKeel.Insights;
using KubeKeel.Resources;
using Xunit.Abstractions;

namespace KubeKeel.Core.Tests;

/// <summary>A scan of a real cluster with the built-in rules: skipped unless KUBEKEEL_LIVE_INSIGHTS names a context. Read-only.</summary>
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

        var scan = await InsightScan.RunAsync(api, discovery, rules, ns: null);
        var findings = InsightEngine.Evaluate(rules, new InsightInput(scan.Objects, scan.At) { PodMetrics = scan.PodMetrics });

        output.WriteLine($"{scan.Objects.Count} objects, {scan.PodMetrics.Count} pod metrics, {findings.Count} findings");
        foreach (var (kind, problem) in scan.Problems)
        {
            output.WriteLine($"  problem: {kind}: {problem}");
        }

        foreach (var f in findings.OrderByDescending(f => f.Severity).ThenBy(f => f.Rule.Id))
        {
            output.WriteLine($"  {f.Severity,-8} {f.Rule.Id,-24} {f.Object.Kind}/{InsightScan.NamespaceOf(f)}/{f.Object.Name} [{f.Part}] {f.Message}");
        }

        Assert.Contains(scan.Objects, o => o.Kind == "Pod");
        Assert.DoesNotContain(scan.Problems, p => p.Kind is "Pod" or "Deployment");
    }
}
