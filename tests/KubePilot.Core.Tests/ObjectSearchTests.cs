using KubePilot.Api;
using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class ObjectSearchTests
{
    private static ResourceType T(string group, string kind, string plural, bool namespaced = true, string[]? shortNames = null, string[]? verbs = null) =>
        new()
        {
            Group = group, Version = "v1", Kind = kind, Plural = plural, Singular = kind.ToLowerInvariant(), Namespaced = namespaced,
            ShortNames = shortNames ?? [], Verbs = verbs ?? ["list", "watch"]
        };

    private static readonly ResourceType Deployments = T("apps", "Deployment", "deployments", shortNames: ["deploy"]);
    private static readonly ResourceType Services = T("", "Service", "services", shortNames: ["svc"]);
    private static readonly ResourceType Nodes = T("", "Node", "nodes", namespaced: false);

    private static readonly SearchHit[] Items =
    [
        new(Deployments, "web", "shop", null),
        new(Deployments, "web-admin", "shop", null),
        new(Deployments, "api", "shop", null),
        new(Services, "web", "shop", null),
        new(Services, "my-web", "shop", null),
    ];

    [Fact]
    public void SearchableTypes_SkipsEventsMetricsAndUnlistable()
    {
        var discovery = new DiscoveryResult(
        [
            Deployments, Services,
            T("", "Event", "events"),
            T("events.k8s.io", "Event", "events"),
            T("metrics.k8s.io", "PodMetrics", "pods", verbs: ["get", "list"]),
            T("authorization.k8s.io", "SelfSubjectReview", "selfsubjectreviews", verbs: ["create"])
        ], []);

        Assert.Equal(["deployments", "services"], ObjectSearch.SearchableTypes(discovery).Select(t => t.Plural));
    }

    [Fact]
    public void Match_ByNameSubstring_CaseInsensitive()
    {
        Assert.Equal(["web", "web-admin", "web", "my-web"], ObjectSearch.Match(Items, "WEB").Select(h => h.Name));
    }

    [Theory]
    [InlineData("deploy web", new[] { "web", "web-admin" })]
    [InlineData("svc web", new[] { "web", "my-web" })]
    [InlineData("services", new[] { "web", "my-web" })]
    [InlineData("web admin", new[] { "web-admin" })]
    [InlineData("nothing", new string[0])]
    [InlineData("  ", new string[0])]
    public void Match_TermsCanNameTheKind(string query, string[] expected)
    {
        Assert.Equal(expected, ObjectSearch.Match(Items, query).Select(h => h.Name));
    }

    [Fact]
    public void Rank_PutsExactThenPrefixMatchesFirst()
    {
        var ranked = ObjectSearch.Rank(ObjectSearch.Match(Items, "web"), "web").Select(h => $"{h.Type.Kind}/{h.Name}");

        Assert.Equal(["Deployment/web", "Service/web", "Deployment/web-admin", "Service/my-web"], ranked);
    }

    [Fact]
    public async Task Load_PagesListsMetadataOnly_AndReportsFailuresPerType()
    {
        var api = new FakeKubeApi
        {
            OnGet = path => path switch
            {
                "/apis/apps/v1/namespaces/shop/deployments?limit=500" =>
                    Json("""{"metadata":{"continue":"p2"},"items":[{"metadata":{"name":"web","namespace":"shop","creationTimestamp":"2025-01-01T00:00:00Z"}}]}"""),
                "/apis/apps/v1/namespaces/shop/deployments?limit=500&continue=p2" =>
                    Json("""{"metadata":{},"items":[{"metadata":{"name":"api","namespace":"shop"}}]}"""),
                "/api/v1/nodes?limit=500" => Json("""{"items":[{"metadata":{"name":"node-1"}}]}"""),
                "/api/v1/namespaces/shop/services?limit=500" => throw new KubeApiException(System.Net.HttpStatusCode.Forbidden, "services is forbidden"),
                _ => throw new InvalidOperationException(path)
            }
        };

        var parts = new List<SearchIndexPart>();
        await foreach (var part in ObjectSearch.LoadAsync(api, [Deployments, Services, Nodes], "shop"))
        {
            parts.Add(part);
        }

        var byType = parts.ToDictionary(p => p.Type.Plural);
        Assert.Equal(["web", "api"], byType["deployments"].Items.Select(i => i.Name));
        Assert.NotNull(byType["deployments"].Items[0].Created);
        Assert.Equal("node-1", byType["nodes"].Items.Single().Key); // cluster-scoped: listed regardless of namespace
        Assert.Equal("services is forbidden", byType["services"].Error);
    }
}
