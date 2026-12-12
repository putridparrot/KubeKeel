using System.Text.Json;
using KubeKeel.Api;
using KubeKeel.Editing;
using KubeKeel.Insights;
using KubeKeel.Resources;

namespace KubeKeel.Core.Tests;

public class InsightFixTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static KubeObject Obj(string json) => new(JsonDocument.Parse(json).RootElement.Clone());

    private static InsightRule Rule(string id) => InsightRules.Load(null).Rules.Single(r => r.Id == id);

    private static readonly ResourceType Deployments = new() { Group = "apps", Version = "v1", Kind = "Deployment", Plural = "deployments", Namespaced = true, Verbs = ["patch"] };

    private static KubeObject Deployment(string containers = """[{"name":"api","image":"a:1","resources":{"requests":{"memory":"300Mi"}}},{"name":"sidecar","image":"b:1"}]""") => Obj(
        """{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"shop"},"spec":{"replicas":1,"selector":{"matchLabels":{"app":"web"}},"template":{"metadata":{"labels":{"app":"web"}},"spec":{"containers":"""
        + containers + "}}}}");

    private static InsightFinding Find(string ruleId, KubeObject item, string? part = null) =>
        InsightEngine.Evaluate([Rule(ruleId)], new InsightInput([item], Now)).Single(f => part is null || f.Part == part);

    private static Dictionary<string, string> Defaults(InsightFinding f) => InsightFixes.Inputs(f).ToDictionary(p => p.Name, p => p.Default ?? "");

    [Fact]
    public void APodSpecPatch_ReachesTheTemplate_AndNamesTheContainer()
    {
        var finding = Find("privilege-escalation", Deployment(), "sidecar");

        var patch = JsonDocument.Parse(InsightFixes.PatchJson(finding, Defaults(finding))).RootElement;

        var container = patch.GetProperty("spec").GetProperty("template").GetProperty("spec").GetProperty("containers").EnumerateArray().Single();
        Assert.Equal("sidecar", container.GetProperty("name").GetString());
        Assert.False(container.GetProperty("securityContext").GetProperty("allowPrivilegeEscalation").GetBoolean());
    }

    [Fact]
    public void ACronJobsPatch_GoesThroughItsJobTemplate()
    {
        var cronJob = Obj("""{"kind":"CronJob","metadata":{"name":"nightly","namespace":"shop"},"spec":{"jobTemplate":{"spec":{"template":{"spec":{"containers":[{"name":"job","image":"j:1"}]}}}}}}""");
        var finding = Find("privilege-escalation", cronJob);

        var patch = JsonDocument.Parse(InsightFixes.PatchJson(finding, Defaults(finding))).RootElement;

        Assert.Equal(JsonValueKind.Array, patch.GetProperty("spec").GetProperty("jobTemplate").GetProperty("spec").GetProperty("template").GetProperty("spec").GetProperty("containers").ValueKind);
    }

    [Fact]
    public void AskedValues_DefaultFromTheFinding_ThenAFallback_AndGoIntoThePatch()
    {
        var api = Find("no-memory-limit", Deployment(), "api");
        var sidecar = Find("no-memory-limit", Deployment(), "sidecar");

        Assert.Equal("300Mi", Defaults(api)["memory"]);      // its request
        Assert.Equal("512Mi", Defaults(sidecar)["memory"]);  // none: the fallback

        var preview = InsightFixes.PatchPreview(api, new Dictionary<string, string> { ["memory"] = "768Mi" });
        Assert.Contains("memory: 768Mi", preview);
        Assert.Contains("name: api", preview);
    }

    [Fact]
    public void Replicas_ArePatchedAsANumber()
    {
        var finding = Find("single-replica", Deployment());

        var patch = JsonDocument.Parse(InsightFixes.PatchJson(finding, new Dictionary<string, string> { ["replicas"] = "3" })).RootElement;

        Assert.Equal(3, patch.GetProperty("spec").GetProperty("replicas").GetInt32());
        Assert.False(patch.GetProperty("spec").TryGetProperty("template", out _)); // an object rule: not wrapped
    }

    [Fact]
    public void ADisruptionBudget_IsCreated_SelectingTheWorkloadsPods()
    {
        var web = Deployment().Json.GetRawText().Replace("\"replicas\":1", "\"replicas\":3");
        var finding = Find("no-disruption-budget", Obj(web));
        Assert.True(InsightFixes.CanFix(finding));
        Assert.False(InsightFixes.IsPatch(finding));

        var yaml = InsightFixes.CreateYaml(finding, Defaults(finding));
        var pdb = YamlJson.ParseDocuments(yaml).Single()!;

        Assert.StartsWith("# Keeps all but one of web's pods up", yaml); // its comments kept
        Assert.Contains("    matchLabels:\n      app: web", yaml);          // the selector as YAML, not JSON

        Assert.Equal("PodDisruptionBudget", pdb["kind"]!.GetValue<string>());
        Assert.Equal("shop", pdb["metadata"]!["namespace"]!.GetValue<string>());
        Assert.Equal("web", pdb["spec"]!["selector"]!["matchLabels"]!["app"]!.GetValue<string>());
    }

    [Fact]
    public void ANetworkPolicy_IsCreatedInTheNamespace()
    {
        var ns = Obj("""{"kind":"Namespace","metadata":{"name":"shop"}}""");
        var pod = Obj("""{"kind":"Pod","metadata":{"name":"p","namespace":"shop"}}""");
        var finding = InsightEngine.Evaluate([Rule("no-network-policy")], new InsightInput([ns, pod], Now)).Single();

        var policy = YamlJson.ParseDocuments(InsightFixes.CreateYaml(finding, Defaults(finding))).Single()!;

        Assert.Equal("shop", policy["metadata"]!["namespace"]!.GetValue<string>());
        Assert.Equal(0, policy["spec"]!["podSelector"]!.AsObject().Count); // every pod in it
    }

    [Fact]
    public void APodItself_CantBePatched_ItsControllerCan()
    {
        var pod = Obj("""{"kind":"Pod","metadata":{"name":"p","namespace":"shop"},"spec":{"containers":[{"name":"a","image":"a:1"}]}}""");

        Assert.False(InsightFixes.CanFix(Find("privilege-escalation", pod)));
        Assert.True(InsightFixes.CanFix(Find("privilege-escalation", Deployment(), "api")));
        Assert.False(InsightFixes.CanFix(Find("privileged", Obj(Deployment().Json.GetRawText().Replace("\"image\":\"a:1\"", "\"image\":\"a:1\",\"securityContext\":{\"privileged\":true}")))));
    }

    [Fact]
    public async Task Apply_StrategicMergesTheObject_AndADryRunSavesNothing()
    {
        var api = new FakeKubeApi { OnPatch = _ => FakeKubeApi.Json("{}") };
        var finding = Find("privilege-escalation", Deployment(), "api");

        await InsightFixes.ApplyAsync(api, Deployments, finding, Defaults(finding), dryRun: true);
        await InsightFixes.ApplyAsync(api, Deployments, finding, Defaults(finding), dryRun: false);

        var patches = api.Patches.ToList();
        Assert.Equal("/apis/apps/v1/namespaces/shop/deployments/web?dryRun=All", patches[0].Path);
        Assert.Equal("/apis/apps/v1/namespaces/shop/deployments/web", patches[1].Path);
        Assert.All(patches, p => Assert.Equal(PatchTypes.StrategicMerge, p.ContentType));
    }

    [Fact]
    public void CustomResources_GetAMergePatch()
    {
        var crd = new ResourceType { Group = "example.com", Version = "v1", Kind = "Widget", Plural = "widgets", Namespaced = true };

        Assert.Equal(PatchTypes.MergePatch, InsightFixes.PatchType(crd));
        Assert.Equal(PatchTypes.StrategicMerge, InsightFixes.PatchType(Deployments));
    }

    [Fact]
    public void BuiltInFixes_AreOnlyTheOnesSafeToAutomate()
    {
        var withFixes = InsightRules.Load(null).Rules.Where(r => r.Autofix is not null).Select(r => r.Id).ToList();
        Assert.Equal(["cpu-throttled", "may-run-as-root", "memory-near-limit", "no-disruption-budget", "no-memory-limit", "no-network-policy", "no-requests", "oom-killed",
                      "over-requested-cpu", "over-requested-memory", "privilege-escalation", "single-replica", "writable-root-filesystem"],
            withFixes.Order());
    }

    [Theory]
    [InlineData("autofix: { patch: 'a: {{x}}' }", "{{x}} isn't in ask")]
    [InlineData("autofix: { title: t }", "either patch")]
    [InlineData("autofix: { patch: 'a: 1', create: 'b: 2' }", "either patch")]
    public void InvalidFixes_SayWhatsWrong(string autofix, string expected)
    {
        var yaml = "id: a\ntitle: A\nkinds: [Deployment]\nmessage: m\nwhen: { path: x, exists: false }\n" + autofix;
        Assert.Contains(expected, Assert.Throws<FormatException>(() => InsightRules.Parse(yaml, "t")).Message);
    }

    // ---------- undo ----------

    [Fact]
    public void Reverse_PutsBackWhatWasThere_AndRemovesWhatWasnt()
    {
        var before = Deployment("""[{"name":"api","resources":{"limits":{"memory":"256Mi"}}},{"name":"sidecar"}]""").Json;
        var patch = System.Text.Json.Nodes.JsonNode.Parse("""
            {"spec":{"replicas":3,"template":{"spec":{"containers":[
              {"name":"api","resources":{"limits":{"memory":"1Gi"},"requests":{"cpu":"100m"}}},
              {"name":"new-one","image":"x"}]}}}}
            """);

        var undo = InsightFixes.Reverse(before, patch, strategic: true)!.ToJsonString();

        Assert.Equal("""{"spec":{"replicas":1,"template":{"spec":{"containers":[{"name":"api","resources":{"limits":{"memory":"256Mi"},"requests":null}},{"$patch":"delete","name":"new-one"}]}}}}""", undo);
    }

    [Fact]
    public void Reverse_OfAMergePatch_PutsAListBackWhole()
    {
        var before = Obj("""{"spec":{"hosts":["a","b"]}}""").Json;

        Assert.Equal("""{"spec":{"hosts":["a","b"]}}""", InsightFixes.Reverse(before, System.Text.Json.Nodes.JsonNode.Parse("""{"spec":{"hosts":["c"]}}"""), strategic: false)!.ToJsonString());
    }

    [Fact]
    public async Task ApplyWithUndo_ReadsFirst_ThenUndoPutsItBack()
    {
        var api = new FakeKubeApi { OnGet = _ => Deployment().Json, OnPatch = _ => FakeKubeApi.Json("{}") };
        var finding = Find("privilege-escalation", Deployment(), "api");

        var undo = await InsightFixes.ApplyWithUndoAsync(api, Deployments, finding, Defaults(finding));
        await InsightFixes.UndoAsync(api, undo);

        var patches = api.Patches.ToList();
        Assert.Equal("Deployment shop/web", undo.What);
        Assert.Equal(patches[0].Path, patches[1].Path);
        var container = patches[1].BodyJson.GetProperty("spec").GetProperty("template").GetProperty("spec").GetProperty("containers")[0];
        Assert.Equal("api", container.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, container.GetProperty("securityContext").ValueKind); // it had none
    }

    // ---------- fixes on a pod's controller ----------

    private static (KubeObject Pod, KubeObject ReplicaSet, KubeObject Deployment) Owned()
    {
        var pod = Obj("""
            {"kind":"Pod","metadata":{"name":"web-abc-1","namespace":"shop","ownerReferences":[{"kind":"ReplicaSet","name":"web-abc","controller":true}]},
             "spec":{"containers":[{"name":"api","resources":{"limits":{"memory":"256Mi"}}}]},
             "status":{"containerStatuses":[{"name":"api","restartCount":4,"lastState":{"terminated":{"reason":"OOMKilled"}}}]}}
            """);
        var rs = Obj("""{"kind":"ReplicaSet","metadata":{"name":"web-abc","namespace":"shop","ownerReferences":[{"kind":"Deployment","name":"web","controller":true}]}}""");
        return (pod, rs, Deployment());
    }

    [Fact]
    public void OomKilled_IsFixedOnTheDeployment_WithALimitHalfAsMuchAgain()
    {
        var (pod, rs, deployment) = Owned();
        var finding = InsightEngine.Evaluate([Rule("oom-killed")], new InsightInput([pod, rs, deployment], Now)).Single();

        Assert.Same(deployment, finding.Controller);
        Assert.True(InsightFixes.CanFix(finding));
        Assert.Equal("384Mi", Defaults(finding)["memory"]);

        var patch = JsonDocument.Parse(InsightFixes.PatchJson(finding, Defaults(finding))).RootElement;
        var container = patch.GetProperty("spec").GetProperty("template").GetProperty("spec").GetProperty("containers")[0];
        Assert.Equal("api", container.GetProperty("name").GetString());
        Assert.Equal("384Mi", container.GetProperty("resources").GetProperty("limits").GetProperty("memory").GetString());
    }

    [Fact]
    public void WithoutItsController_APodsFindingCantBeFixed()
    {
        var (pod, rs, _) = Owned();

        // the Deployment wasn't listed: patching the ReplicaSet would just be undone by it
        Assert.False(InsightFixes.CanFix(InsightEngine.Evaluate([Rule("oom-killed")], new InsightInput([pod, rs], Now)).Single()));
        Assert.False(InsightFixes.CanFix(InsightEngine.Evaluate([Rule("oom-killed")], new InsightInput([pod], Now) { Complete = false }).Single()));
    }

    [Theory]
    [InlineData(256L, null, "384Mi")]
    [InlineData(256L, 400L, "640Mi")]   // using more than the limit says (it was killed): from what it used
    [InlineData(null, null, "512Mi")]
    [InlineData(1000L, null, "1536Mi")] // rounded up to 64Mi
    public void SuggestedLimits(long? limitMi, long? usedMi, string expected) =>
        Assert.Equal(expected, InsightAnalyzers.SuggestLimit(limitMi * 1024m * 1024m, usedMi * 1024m * 1024m));
}