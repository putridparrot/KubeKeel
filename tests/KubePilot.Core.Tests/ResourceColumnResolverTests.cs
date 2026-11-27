using System.Net;
using KubePilot.Api;
using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class ResourceColumnResolverTests
{
    private static readonly ResourceType Widgets = new()
    {
        Group = "example.com", Version = "v1", Kind = "Widget", Plural = "widgets", Namespaced = true, Verbs = ["list", "watch"]
    };

    private const string WidgetCrd = """
        {"spec":{"group":"example.com","versions":[
          {"name":"v1alpha1","additionalPrinterColumns":[{"name":"OLD","type":"string","jsonPath":".spec.old"}]},
          {"name":"v1","additionalPrinterColumns":[
            {"name":"READY","type":"string","jsonPath":".status.conditions[?(@.type==\"Ready\")].status"},
            {"name":"Replicas","type":"integer","jsonPath":".spec.replicas"},
            {"name":"Detail","type":"string","priority":1,"jsonPath":".spec.detail"},
            {"name":"Last-Run","type":"date","jsonPath":".status.lastRun"},
            {"name":"AGE","type":"date","jsonPath":".metadata.creationTimestamp"}
          ]}
        ]}}
        """;

    private static KubeObject Widget(string json) => new(Json(json));

    [Fact]
    public void FromCrd_UsesPriorityZeroPrinterColumnsForTheServedVersion()
    {
        var columns = ResourceColumnResolver.FromCrd(Widgets, Json(WidgetCrd));

        Assert.Equal(["Namespace", "Name", "Ready", "Replicas", "Last Run", "Age"], columns.Select(c => c.Title));
    }

    [Fact]
    public void FromCrd_ColumnsEvaluateJsonPathsAndSortByType()
    {
        var columns = ResourceColumnResolver.FromCrd(Widgets, Json(WidgetCrd)).ToDictionary(c => c.Title);
        var item = Widget("""
            {"metadata":{"name":"w","namespace":"n","creationTimestamp":"2025-01-01T00:00:00Z"},
             "spec":{"replicas":10},
             "status":{"lastRun":"2025-01-02T00:00:00Z","conditions":[{"type":"Ready","status":"True"}]}}
            """);
        var smaller = Widget("""{"metadata":{"name":"x"},"spec":{"replicas":9}}""");

        Assert.Equal("True", columns["Ready"].Value(item));
        Assert.Equal("10", columns["Replicas"].Value(item));
        Assert.True(columns["Replicas"].SortValue(smaller)!.CompareTo(columns["Replicas"].SortValue(item)) < 0); // numeric, not "10" < "9"
        Assert.EndsWith("d", columns["Last Run"].Value(item)); // rendered as an age
    }

    [Fact]
    public void FromCrd_WithoutPrinterColumns_FallsBackToDefaults()
    {
        var crd = Json("""{"spec":{"versions":[{"name":"v1"}]}}""");

        Assert.Equal(["Namespace", "Name", "Age"], ResourceColumnResolver.FromCrd(Widgets, crd).Select(c => c.Title));
    }

    [Fact]
    public async Task Resolver_FetchesTheCrdOnceAndCaches()
    {
        var api = new FakeKubeApi
        {
            OnGet = path => path == "/apis/apiextensions.k8s.io/v1/customresourcedefinitions/widgets.example.com"
                ? Json(WidgetCrd)
                : throw new InvalidOperationException(path)
        };
        var resolver = new ResourceColumnResolver(_ => api);

        var first = await resolver.GetColumnsAsync("dev", Widgets);
        var second = await resolver.GetColumnsAsync("dev", Widgets);

        Assert.Contains(first, c => c.Title == "Replicas");
        Assert.Same(first, second);
        Assert.Single(api.Gets);
    }

    [Fact]
    public async Task Resolver_BuiltInAndCoreTypes_DoNotCallTheApi()
    {
        var api = new FakeKubeApi();
        var resolver = new ResourceColumnResolver(_ => api);
        var pods = new ResourceType { Group = "", Version = "v1", Kind = "Pod", Plural = "pods", Namespaced = true };
        var bindings = new ResourceType { Group = "", Version = "v1", Kind = "Binding", Plural = "bindings", Namespaced = true };

        Assert.Contains(await resolver.GetColumnsAsync("dev", pods), c => c.Title == "Restarts");
        Assert.Equal(["Namespace", "Name", "Age"], (await resolver.GetColumnsAsync("dev", bindings)).Select(c => c.Title));
        Assert.Empty(api.Gets);
    }

    [Fact]
    public async Task Resolver_NotACrd_UsesDefaultsAndRemembers()
    {
        var api = new FakeKubeApi { OnGet = _ => throw new KubeApiException(HttpStatusCode.NotFound, "not found") };
        var resolver = new ResourceColumnResolver(_ => api);

        var columns = await resolver.GetColumnsAsync("dev", Widgets);
        await resolver.GetColumnsAsync("dev", Widgets);

        Assert.Equal(["Namespace", "Name", "Age"], columns.Select(c => c.Title));
        Assert.Single(api.Gets);
    }

    [Fact]
    public async Task Resolver_TransientFailure_UsesDefaultsButRetriesNextTime()
    {
        var fail = true;
        var api = new FakeKubeApi { OnGet = _ => fail ? throw new HttpRequestException("timeout") : Json(WidgetCrd) };
        var resolver = new ResourceColumnResolver(_ => api);

        var degraded = await resolver.GetColumnsAsync("dev", Widgets);
        fail = false;
        var recovered = await resolver.GetColumnsAsync("dev", Widgets);

        Assert.DoesNotContain(degraded, c => c.Title == "Replicas");
        Assert.Contains(recovered, c => c.Title == "Replicas");
    }
}
