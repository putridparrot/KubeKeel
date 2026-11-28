using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class ApiDiscoveryTests
{
    private const string CoreV1 = """
        {"groupVersion":"v1","resources":[
          {"name":"pods","singularName":"pod","namespaced":true,"kind":"Pod","verbs":["get","list","watch"],"shortNames":["po"],"categories":["all"]},
          {"name":"pods/log","singularName":"","namespaced":true,"kind":"Pod","verbs":["get"]},
          {"name":"nodes","singularName":"node","namespaced":false,"kind":"Node","verbs":["get","list","watch"],"shortNames":["no"]}
        ]}
        """;

    private const string Groups = """
        {"groups":[
          {"name":"apps","versions":[{"groupVersion":"apps/v1","version":"v1"}],"preferredVersion":{"groupVersion":"apps/v1","version":"v1"}},
          {"name":"metrics.k8s.io","versions":[{"groupVersion":"metrics.k8s.io/v1beta1","version":"v1beta1"}],"preferredVersion":{"groupVersion":"metrics.k8s.io/v1beta1","version":"v1beta1"}},
          {"name":"example.com","versions":[{"groupVersion":"example.com/v2","version":"v2"},{"groupVersion":"example.com/v1","version":"v1"}],"preferredVersion":{"groupVersion":"example.com/v2","version":"v2"}}
        ]}
        """;

    private const string AppsV1 = """
        {"groupVersion":"apps/v1","resources":[
          {"name":"deployments","singularName":"deployment","namespaced":true,"kind":"Deployment","verbs":["list","watch"],"shortNames":["deploy"]},
          {"name":"deployments/scale","singularName":"","namespaced":true,"kind":"Scale","verbs":["get","patch"]}
        ]}
        """;

    private const string ExampleV2 = """
        {"groupVersion":"example.com/v2","resources":[
          {"name":"widgets","singularName":"widget","namespaced":true,"kind":"Widget","verbs":["list","watch"]}
        ]}
        """;

    private static FakeKubeApi Cluster() => new()
    {
        OnGet = path => path switch
        {
            "/api/v1" => Json(CoreV1),
            "/apis" => Json(Groups),
            "/apis/apps/v1" => Json(AppsV1),
            "/apis/example.com/v2" => Json(ExampleV2),
            "/apis/metrics.k8s.io/v1beta1" => throw new HttpRequestException("service unavailable"),
            _ => throw new InvalidOperationException($"Unexpected GET {path}")
        }
    };

    [Fact]
    public async Task Discovers_CoreAndPreferredGroupVersions_SkippingSubresources()
    {
        var api = Cluster();
        var discovery = new ApiDiscovery(_ => api);

        var result = await discovery.GetAsync("dev");

        Assert.Equal(
            ["apps/v1/deployments", "example.com/v2/widgets", "v1/nodes", "v1/pods"],
            result.Types.Select(t => $"{t.GroupVersion}/{t.Plural}").Order(StringComparer.Ordinal));
        Assert.DoesNotContain("/apis/example.com/v1", api.Gets); // only the preferred version
    }

    [Fact]
    public async Task ParsesResourceDetails()
    {
        var api = Cluster();
        var result = await new ApiDiscovery(_ => api).GetAsync("dev");

        var pods = result.Find("core", "v1", "pods")!;
        Assert.Equal("Pod", pods.Kind);
        Assert.True(pods.Namespaced);
        Assert.True(pods.CanList && pods.CanWatch);
        Assert.Equal(["po"], pods.ShortNames);
        Assert.Equal(["all"], pods.Categories);

        var nodes = result.Find("core", "v1", "nodes")!;
        Assert.False(nodes.Namespaced);

        var deployments = result.Find("apps", "v1", "deployments")!;
        Assert.Equal("apps", deployments.Group);
        Assert.Equal("apps/v1", deployments.GroupVersion);
    }

    [Fact]
    public async Task FailingGroup_IsReportedButDoesNotFailDiscovery()
    {
        var api = Cluster();

        var result = await new ApiDiscovery(_ => api).GetAsync("dev");

        var error = Assert.Single(result.Errors);
        Assert.Equal("metrics.k8s.io/v1beta1", error.GroupVersion);
        Assert.Contains("service unavailable", error.Message);
    }

    [Fact]
    public async Task UnreachableCluster_Throws_AndIsNotCached()
    {
        var reachable = false;
        var api = Cluster();
        var inner = api.OnGet;
        api.OnGet = path => reachable ? inner(path) : throw new HttpRequestException("no such host");
        var discovery = new ApiDiscovery(_ => api);

        await Assert.ThrowsAsync<HttpRequestException>(() => discovery.GetAsync("dev"));

        reachable = true;
        var result = await discovery.GetAsync("dev");
        Assert.NotEmpty(result.Types);
    }

    [Fact]
    public async Task Results_AreCachedPerContext_UntilRefreshed()
    {
        var api = Cluster();
        var discovery = new ApiDiscovery(_ => api);

        var first = await discovery.GetAsync("dev");
        var gets = api.Gets.Count;
        var second = await discovery.GetAsync("dev");

        Assert.Same(first, second);
        Assert.Equal(gets, api.Gets.Count);

        var refreshed = await discovery.GetAsync("dev", refresh: true);
        Assert.NotSame(first, refreshed);
        Assert.True(api.Gets.Count > gets);
    }

    [Fact]
    public async Task Refreshed_IsRaisedOnlyForRefreshes()
    {
        var api = Cluster();
        var discovery = new ApiDiscovery(_ => api);
        var refreshed = new List<string>();
        discovery.Refreshed += (_, context) => refreshed.Add(context);

        await discovery.GetAsync("dev");
        await discovery.GetAsync("dev", refresh: true);

        Assert.Equal(["dev"], refreshed);
    }

    [Fact]
    public async Task Find_IsCaseInsensitiveAndUsesCoreForTheEmptyGroup()
    {
        var api = Cluster();
        var result = await new ApiDiscovery(_ => api).GetAsync("dev");

        Assert.NotNull(result.Find("CORE", "V1", "Pods"));
        Assert.Null(result.Find("", "v1", "pods"));
        Assert.Null(result.Find("core", "v1", "pods/log"));
    }
}
