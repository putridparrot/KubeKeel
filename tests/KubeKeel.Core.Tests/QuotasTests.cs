using System.Text.Json;
using KubeKeel.Resources;

namespace KubeKeel.Core.Tests;

public class QuotasTests
{
    private static KubeObject Obj(string json) => new(JsonDocument.Parse(json).RootElement.Clone());

    [Fact]
    public void Lines_AreUsedAgainstHard_InWords_WithQuantitiesForPeople()
    {
        var quota = Obj("""
            {"kind":"ResourceQuota","metadata":{"name":"team","namespace":"shop"},
             "spec":{"hard":{"requests.cpu":"4","limits.memory":"8Gi","pods":"10","count/deployments.apps":"5"}},
             "status":{"hard":{"requests.cpu":"4","limits.memory":"8Gi","pods":"10","count/deployments.apps":"5"},
                       "used":{"requests.cpu":"3700m","limits.memory":"2Gi","pods":"10","count/deployments.apps":"1"}}}
            """);

        var lines = Quotas.Lines(quota);

        Assert.Equal(["CPU requests", "Memory limits", "Pods", "Deployments (count)"], lines.Select(l => l.Name));
        var cpu = lines[0];
        Assert.Equal(("3700m", "4000m", QuotaLevel.Near), (cpu.Used, cpu.Hard, cpu.Level)); // 93%
        Assert.Equal(("2Gi", "8Gi", QuotaLevel.Ok), (lines[1].Used, lines[1].Hard, lines[1].Level));
        Assert.Equal(QuotaLevel.Full, lines[2].Level);
        Assert.Equal(0.2m, lines[3].Share);
    }

    [Fact]
    public void Lines_BeforeTheApiServerCounts_AreTheSpecsLimits_WithNothingUsed()
    {
        var line = Assert.Single(Quotas.Lines(Obj("""{"kind":"ResourceQuota","metadata":{"name":"q"},"spec":{"hard":{"pods":"0"}}}""")));

        Assert.Equal(("Pods", "0", null, null), (line.Name, line.Hard, line.Used, line.Share));
    }

    [Fact]
    public void Scopes_AreSaidInWords()
    {
        var quota = Obj("""
            {"kind":"ResourceQuota","metadata":{"name":"q"},
             "spec":{"hard":{"pods":"5"},"scopes":["BestEffort"],
                     "scopeSelector":{"matchExpressions":[{"scopeName":"PriorityClass","operator":"In","values":["high","urgent"]}]}}}
            """);

        Assert.Equal(["BestEffort pods only (no requests or limits): counts pods, not CPU or memory", "Pods of priority class high, urgent"], Quotas.Scopes(quota));
        Assert.Empty(Quotas.Scopes(Obj("""{"kind":"ResourceQuota","metadata":{"name":"q"},"spec":{}}""")));
    }

    [Theory]
    [InlineData("requests.storage", "Storage requested")]
    [InlineData("gold.storageclass.storage.k8s.io/requests.storage", "Storage requested in gold")]
    [InlineData("gold.storageclass.storage.k8s.io/persistentvolumeclaims", "Volume claims in gold")]
    [InlineData("services.loadbalancers", "LoadBalancer services")]
    [InlineData("requests.nvidia.com/gpu", "requests.nvidia.com/gpu")] // an extended resource: as given
    public void Describe_KnownResources(string resource, string expected) => Assert.Equal(expected, Quotas.Describe(resource));

    [Fact]
    public void Limits_ALinePerTypeAndResource_CpuAndMemoryFirst()
    {
        var range = Obj("""
            {"kind":"LimitRange","metadata":{"name":"defaults"},
             "spec":{"limits":[
               {"type":"Container","default":{"memory":"512Mi","cpu":"500m"},"defaultRequest":{"cpu":"100m","memory":"256Mi"},
                "max":{"cpu":"2"},"maxLimitRequestRatio":{"cpu":"4"}},
               {"type":"PersistentVolumeClaim","min":{"storage":"1Gi"},"max":{"storage":"50Gi"}}]}}
            """);

        var lines = Quotas.Limits(range);

        Assert.Equal(3, lines.Count);
        Assert.Equal(new LimitLine("Container", "cpu", "100m", "500m", null, "2000m", "4"), lines[0]);
        Assert.Equal(new LimitLine("Container", "memory", "256Mi", "512Mi", null, null, null), lines[1]);
        Assert.Equal(new LimitLine("PersistentVolumeClaim", "storage", null, null, "1Gi", "50Gi", null), lines[2]);
    }
}
