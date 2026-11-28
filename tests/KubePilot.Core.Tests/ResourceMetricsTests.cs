using KubePilot.Metrics;
using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class ResourceMetricsTests
{
    private static KubeObject Obj(string json, string kind, string apiVersion = "v1") => new(Json(json), kind, apiVersion);

    private static ResourceType Type(string kind, string plural, bool namespaced) =>
        new() { Group = "", Version = "v1", Kind = kind, Plural = plural, Namespaced = namespaced, Verbs = ["list", "watch"] };

    private const string Pod = """
        {"metadata":{"name":"web-1","namespace":"shop"},"spec":{"containers":[
          {"name":"a","resources":{"requests":{"cpu":"100m","memory":"64Mi"},"limits":{"cpu":"1"}}},
          {"name":"b","resources":{"requests":{"cpu":"0.15"}}}]}}
        """;

    private const string PodMetrics = """
        {"metadata":{"name":"web-1","namespace":"shop"},"containers":[
          {"name":"a","usage":{"cpu":"12500000n","memory":"40Mi"}},
          {"name":"b","usage":{"cpu":"3m","memory":"10240Ki"}}]}
        """;

    [Theory]
    [InlineData("250m", 0.25)]
    [InlineData("1.5", 1.5)]
    [InlineData("12500000n", 0.0125)]
    [InlineData("128Mi", 134217728)]
    [InlineData("1Gi", 1073741824)]
    [InlineData("1e3", 1000)]
    [InlineData("100M", 100000000)]
    public void Parse_HandlesKubernetesQuantities(string quantity, double expected)
    {
        Assert.Equal((decimal)expected, ResourceMetrics.Parse(quantity));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("lots")]
    public void Parse_InvalidOrMissing_IsNull(string? quantity)
    {
        Assert.Null(ResourceMetrics.Parse(quantity));
    }

    [Theory]
    [InlineData(0.0125, "13m")]
    [InlineData(0.25, "250m")]
    [InlineData(2, "2000m")]
    [InlineData(12.34, "12.3")]
    public void FormatCpu_UsesMillicoresLikeKubectlTop(double cores, string expected)
    {
        Assert.Equal(expected, ResourceMetrics.FormatCpu((decimal)cores));
    }

    [Theory]
    [InlineData(512, "512")]
    [InlineData(1536, "1.5Ki")]
    [InlineData(134217728, "128Mi")]
    [InlineData(1610612736, "1.5Gi")]
    public void FormatMemory_UsesBinaryUnits(double bytes, string expected)
    {
        Assert.Equal(expected, ResourceMetrics.FormatMemory((decimal)bytes));
    }

    [Fact]
    public void PodUsage_SumsContainers()
    {
        var usage = ResourceMetrics.UsageOf(Obj(PodMetrics, "PodMetrics", "metrics.k8s.io/v1beta1"));

        Assert.Equal(0.0155m, usage.Cpu);
        Assert.Equal(50m * 1024 * 1024, usage.Memory);
    }

    [Fact]
    public void ContainerUsage_IsByName()
    {
        var usage = ResourceMetrics.ContainerUsage(Obj(PodMetrics, "PodMetrics", "metrics.k8s.io/v1beta1"));

        Assert.Equal(0.003m, usage["b"].Cpu);
    }

    [Fact]
    public void PodResources_CountsAResourceOnlyWhenEveryContainerSetsIt()
    {
        var pod = Obj(Pod, "Pod");

        var requests = ResourceMetrics.PodResources(pod, "requests");
        var limits = ResourceMetrics.PodResources(pod, "limits");

        Assert.Equal(0.25m, requests.Cpu);
        Assert.Null(requests.Memory); // container b has no memory request
        Assert.Null(limits.Cpu);      // container b has no cpu limit
    }

    [Fact]
    public void PodColumns_ShowUsageAgainstRequests_AndSortByUsage()
    {
        var metrics = Obj(PodMetrics, "PodMetrics", "metrics.k8s.io/v1beta1");
        var columns = ResourceMetrics.Columns(Type("Pod", "pods", true), key => key == "shop/web-1" ? metrics : null);
        var pod = Obj(Pod, "Pod");

        Assert.Equal(["CPU", "Memory"], columns.Select(c => c.Title));
        Assert.Equal("16m / 250m", columns[0].Value(pod));
        Assert.Equal("50Mi", columns[1].Value(pod)); // no total memory request to compare with
        Assert.Equal(0.0155m, columns[0].SortValue(pod));
    }

    [Fact]
    public void PodColumns_WithoutMetrics_AreEmptyAndSortLast()
    {
        var columns = ResourceMetrics.Columns(Type("Pod", "pods", true), _ => null);
        var pod = Obj(Pod, "Pod");

        Assert.Null(columns[0].Value(pod));
        Assert.Equal(-1m, columns[0].SortValue(pod));
    }

    [Fact]
    public void NodeColumns_ShowPercentOfAllocatable()
    {
        var node = Obj("""{"metadata":{"name":"n1"},"status":{"allocatable":{"cpu":"4","memory":"8Gi"}}}""", "Node");
        var metrics = Obj("""{"metadata":{"name":"n1"},"usage":{"cpu":"1","memory":"2Gi"}}""", "NodeMetrics", "metrics.k8s.io/v1beta1");

        var columns = ResourceMetrics.Columns(Type("Node", "nodes", false), key => key == "n1" ? metrics : null);

        Assert.Equal("1000m (25%)", columns[0].Value(node));
        Assert.Equal("2Gi (25%)", columns[1].Value(node));
    }

    [Fact]
    public void Containers_PairUsageWithRequestsAndLimits()
    {
        var rows = ResourceMetrics.Containers(Obj(Pod, "Pod"), Obj(PodMetrics, "PodMetrics", "metrics.k8s.io/v1beta1"));

        Assert.Equal(["a", "b"], rows.Select(r => r.Container));
        Assert.Equal(0.0125m, rows[0].Used!.Value.Cpu);
        Assert.Equal((0.1m, 1m), (rows[0].Requests.Cpu, rows[0].Limits.Cpu));
        Assert.Equal(0.0125m, rows[0].CpuOfLimit);
        Assert.Null(rows[0].MemoryOfLimit); // no memory limit
        Assert.Null(rows[1].Limits.Cpu);
    }

    [Fact]
    public void Containers_WithoutMetrics_StillShowRequestsAndLimits()
    {
        var rows = ResourceMetrics.Containers(Obj(Pod, "Pod"), null);

        Assert.All(rows, r => Assert.Null(r.Used));
        Assert.Equal(64m * 1024 * 1024, rows[0].Requests.Memory);
    }

    [Fact]
    public void OtherKinds_GetNoColumns()
    {
        Assert.Empty(ResourceMetrics.Columns(Type("Service", "services", true), _ => null));
    }

    [Fact]
    public void InsertColumns_GoesBeforeAge()
    {
        var pods = Type("Pod", "pods", true);
        var columns = ResourceMetrics.InsertColumns(ResourceColumns.For(pods), ResourceMetrics.Columns(pods, _ => null));

        Assert.Equal(["CPU", "Memory", "Age"], columns.TakeLast(3).Select(c => c.Title));
    }
}
