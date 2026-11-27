using System.Net;
using KubePilot.Api;
using KubePilot.Editing;
using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class YamlApplierTests
{
    private static readonly ResourceType ConfigMaps = new()
    {
        Group = "", Version = "v1", Kind = "ConfigMap", Plural = "configmaps", Namespaced = true, Verbs = ["get", "patch"]
    };

    private static readonly ResourceType Namespaces = new()
    {
        Group = "", Version = "v1", Kind = "Namespace", Plural = "namespaces", Namespaced = false, Verbs = ["get", "patch"]
    };

    private static readonly ResourceType Widgets = new()
    {
        Group = "example.com", Version = "v1", Kind = "Widget", Plural = "widgets", Namespaced = true, Verbs = ["get", "patch"]
    };

    private static Func<bool, Task<DiscoveryResult>> Discovery(params ResourceType[] types) =>
        _ => Task.FromResult(new DiscoveryResult(types, []));

    // GET says whether the object exists; PATCH echoes the body back with a resourceVersion
    private static FakeKubeApi Cluster(Dictionary<string, string>? existing = null) => new()
    {
        OnGet = path => existing?.TryGetValue(path, out var rv) == true
            ? Json($$$"""{"metadata":{"resourceVersion":"{{{rv}}}"}}""")
            : throw new KubeApiException(HttpStatusCode.NotFound, "not found"),
        OnPatch = patch =>
        {
            var path = patch.Path[..patch.Path.IndexOf('?')];
            var rv = existing?.GetValueOrDefault(path) ?? "1";
            var changed = !patch.Body.Contains("\"unchanged\"");
            return Json(patch.Body.Replace("\"metadata\":{", $"\"metadata\":{{\"resourceVersion\":\"{(changed ? rv + "0" : rv)}\","));
        }
    };

    [Fact]
    public async Task AppliesEachDocumentWithServerSideApply()
    {
        var api = Cluster();

        var results = await YamlApplier.ApplyAsync(api, Discovery(ConfigMaps, Namespaces), """
            apiVersion: v1
            kind: Namespace
            metadata: { name: shop }
            ---
            apiVersion: v1
            kind: ConfigMap
            metadata: { name: settings, namespace: shop }
            data: { mode: "fast" }
            """, defaultNamespace: null, dryRun: false, force: false);

        Assert.All(results, r => Assert.Equal(ApplyOutcome.Created, r.Outcome));
        Assert.Equal(
            ["/api/v1/namespaces/shop?fieldManager=kubepilot&fieldValidation=Strict", "/api/v1/namespaces/shop/configmaps/settings?fieldManager=kubepilot&fieldValidation=Strict"],
            api.Patches.Select(p => p.Path));
        Assert.All(api.Patches, p => Assert.Equal(PatchTypes.Apply, p.ContentType));
    }

    [Fact]
    public async Task NamespacedObjectsWithoutNamespace_UseTheDefault()
    {
        var api = Cluster();

        var results = await YamlApplier.ApplyAsync(api, Discovery(ConfigMaps), """
            apiVersion: v1
            kind: ConfigMap
            metadata: { name: settings }
            """, defaultNamespace: "team-a", dryRun: false, force: false);

        Assert.Equal("team-a", results.Single().Namespace);
        Assert.Equal("team-a", api.Patches.Single().BodyJson.GetProperty("metadata").GetProperty("namespace").GetString());
    }

    [Fact]
    public async Task ReportsConfiguredAndUnchanged()
    {
        var api = Cluster(new()
        {
            ["/api/v1/namespaces/default/configmaps/a"] = "5",
            ["/api/v1/namespaces/default/configmaps/b"] = "7"
        });

        var results = await YamlApplier.ApplyAsync(api, Discovery(ConfigMaps), """
            apiVersion: v1
            kind: ConfigMap
            metadata: { name: a }
            data: { k: changed }
            ---
            apiVersion: v1
            kind: ConfigMap
            metadata: { name: b }
            data: { k: unchanged }
            """, defaultNamespace: null, dryRun: false, force: false);

        Assert.Equal([ApplyOutcome.Configured, ApplyOutcome.Unchanged], results.Select(r => r.Outcome));
    }

    [Fact]
    public async Task DryRunAndForce_AreSentAsQueryParameters()
    {
        var api = Cluster();

        var results = await YamlApplier.ApplyAsync(api, Discovery(ConfigMaps), """
            apiVersion: v1
            kind: ConfigMap
            metadata: { name: a }
            """, defaultNamespace: null, dryRun: true, force: true);

        Assert.Equal(ApplyOutcome.Valid, results.Single().Outcome);
        Assert.Equal("/api/v1/namespaces/default/configmaps/a?fieldManager=kubepilot&fieldValidation=Strict&force=true&dryRun=All", api.Patches.Single().Path);
    }

    [Fact]
    public async Task ListsAreExpanded()
    {
        var api = Cluster();

        var results = await YamlApplier.ApplyAsync(api, Discovery(ConfigMaps), """
            apiVersion: v1
            kind: List
            items:
              - { apiVersion: v1, kind: ConfigMap, metadata: { name: a } }
              - { apiVersion: v1, kind: ConfigMap, metadata: { name: b } }
            """, defaultNamespace: null, dryRun: false, force: false);

        Assert.Equal(["a", "b"], results.Select(r => r.Name));
        Assert.Equal([1, 2], results.Select(r => r.Document));
    }

    [Fact]
    public async Task UnknownKind_RefreshesDiscoveryOnceThenFails()
    {
        var api = Cluster();
        var refreshes = 0;

        var results = await YamlApplier.ApplyAsync(api, refresh =>
        {
            if (refresh) refreshes++;
            return Task.FromResult(new DiscoveryResult([ConfigMaps], []));
        }, """
            apiVersion: example.com/v1
            kind: Widget
            metadata: { name: w }
            ---
            apiVersion: example.com/v1
            kind: Gadget
            metadata: { name: g }
            """, defaultNamespace: null, dryRun: false, force: false);

        Assert.All(results, r => Assert.Equal(ApplyOutcome.Failed, r.Outcome));
        Assert.Equal(1, refreshes);
        Assert.Empty(api.Patches);
    }

    [Fact]
    public async Task KindFromACrdAppliedEarlier_IsFoundAfterRefresh()
    {
        var api = Cluster();

        var results = await YamlApplier.ApplyAsync(api,
            refresh => Task.FromResult(new DiscoveryResult(refresh ? [ConfigMaps, Widgets] : [ConfigMaps], [])), """
            apiVersion: example.com/v1
            kind: Widget
            metadata: { name: w }
            """, defaultNamespace: null, dryRun: false, force: false);

        Assert.Equal(ApplyOutcome.Created, results.Single().Outcome);
    }

    [Fact]
    public async Task InvalidObjects_FailIndividually()
    {
        var api = Cluster();

        var results = await YamlApplier.ApplyAsync(api, Discovery(ConfigMaps), """
            kind: ConfigMap
            metadata: { name: no-api-version }
            ---
            apiVersion: v1
            kind: ConfigMap
            metadata: { generateName: gen- }
            ---
            - just a list
            ---
            apiVersion: v1
            kind: ConfigMap
            metadata: { name: fine }
            """, defaultNamespace: null, dryRun: false, force: false);

        Assert.Equal([ApplyOutcome.Failed, ApplyOutcome.Failed, ApplyOutcome.Failed, ApplyOutcome.Created], results.Select(r => r.Outcome));
        Assert.Contains("generateName", results[1].Message);
    }

    [Fact]
    public async Task Conflict_SuggestsForce()
    {
        var api = Cluster();
        api.OnPatch = _ => throw new KubeApiException(HttpStatusCode.Conflict, "Apply failed with 1 conflict: conflict with \"kubectl\": .data.k");

        var results = await YamlApplier.ApplyAsync(api, Discovery(ConfigMaps), """
            apiVersion: v1
            kind: ConfigMap
            metadata: { name: a }
            """, defaultNamespace: null, dryRun: false, force: false);

        Assert.Contains("Force conflicts", results.Single().Message);
    }

    [Fact]
    public async Task ClusterScopedObjects_DropAnyNamespace()
    {
        var api = Cluster();

        await YamlApplier.ApplyAsync(api, Discovery(Namespaces), """
            apiVersion: v1
            kind: Namespace
            metadata: { name: shop, namespace: ignored }
            """, defaultNamespace: "x", dryRun: false, force: false);

        Assert.False(api.Patches.Single().BodyJson.GetProperty("metadata").TryGetProperty("namespace", out _));
    }

    [Fact]
    public async Task InvalidYaml_Throws_AndNothingIsApplied()
    {
        var api = Cluster();

        await Assert.ThrowsAsync<YamlParseException>(() =>
            YamlApplier.ApplyAsync(api, Discovery(ConfigMaps), "a: [oops", null, false, false));

        Assert.Empty(api.Patches);
    }
}
