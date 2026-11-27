using System.Net;
using KubePilot.Actions;
using KubePilot.Api;
using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class ResourceActionsTests
{
    private static ResourceType T(string group, string kind, string plural, bool namespaced = true, params string[] verbs) => new()
    {
        Group = group, Version = "v1", Kind = kind, Plural = plural, Namespaced = namespaced,
        Verbs = verbs.Length == 0 ? ["get", "list", "watch", "patch", "delete"] : verbs
    };

    private static readonly ResourceType Deployments = T("apps", "Deployment", "deployments");
    private static readonly ResourceType StatefulSets = T("apps", "StatefulSet", "statefulsets");
    private static readonly ResourceType CronJobs = T("batch", "CronJob", "cronjobs");
    private static readonly ResourceType Nodes = T("", "Node", "nodes", namespaced: false);
    private static readonly ResourceType Pods = T("", "Pod", "pods");
    private static readonly ResourceType Namespaces = T("", "Namespace", "namespaces", namespaced: false);
    private static readonly ResourceType Events = T("", "Event", "events", true, "get", "list", "watch");

    private static KubeObject Obj(string json, ResourceType type) => new(Json(json), type.Kind, type.GroupVersion);

    private static KubeObject Deployment(int revision = 3, bool paused = false) => Obj("""
        {"metadata":{"name":"web","namespace":"shop","uid":"dep-uid","resourceVersion":"50",
                     "annotations":{"deployment.kubernetes.io/revision":"REVISION"}},
         "spec":{"replicas":2,"paused":PAUSED}}
        """.Replace("REVISION", revision.ToString()).Replace("PAUSED", paused ? "true" : "false"), Deployments);

    private static string[] Titles(ResourceType type, KubeObject item) => ResourceActions.For(type, item).Select(a => a.Title).ToArray();

    private static Task<ActionResult> Run(string id, ResourceType type, KubeObject item, FakeKubeApi api, ActionInput? input = null, bool dryRun = false) =>
        ResourceActions.RunAsync(ResourceActions.For(type, item).Single(a => a.Id == id), new ActionContext(api, type, item), input ?? new ActionInput(), dryRun);

    // ---------- which actions apply ----------

    [Fact]
    public void Deployment_GetsWorkloadActions()
    {
        Assert.Equal(["Scale", "Restart", "Pause rollout", "Roll back", "Delete"], Titles(Deployments, Deployment()));
        Assert.Equal(["Scale", "Restart", "Resume rollout", "Roll back", "Delete"], Titles(Deployments, Deployment(paused: true)));
        Assert.DoesNotContain("Roll back", Titles(Deployments, Deployment(revision: 1))); // nothing to go back to
    }

    [Fact]
    public void OtherKinds_GetTheirActions()
    {
        Assert.Equal(["Scale", "Restart", "Delete"], Titles(StatefulSets, Obj("""{"metadata":{"name":"db","namespace":"x"}}""", StatefulSets)));
        Assert.Equal(["Suspend", "Run now", "Delete"], Titles(CronJobs, Obj("""{"metadata":{"name":"c","namespace":"x"},"spec":{}}""", CronJobs)));
        Assert.Equal(["Resume", "Run now", "Delete"], Titles(CronJobs, Obj("""{"metadata":{"name":"c","namespace":"x"},"spec":{"suspend":true}}""", CronJobs)));
        Assert.Equal(["Cordon", "Drain", "Delete"], Titles(Nodes, Obj("""{"metadata":{"name":"n1"}}""", Nodes)));
        Assert.Equal(["Uncordon", "Drain", "Delete"], Titles(Nodes, Obj("""{"metadata":{"name":"n1"},"spec":{"unschedulable":true}}""", Nodes)));
        Assert.Empty(Titles(Events, Obj("""{"metadata":{"name":"e","namespace":"x"}}""", Events))); // no delete verb
    }

    // ---------- kubectl equivalents ----------

    [Fact]
    public void KubectlEquivalents()
    {
        var deployment = Deployment();
        var node = Obj("""{"metadata":{"name":"n1"}}""", Nodes);
        string K(string id, ResourceType type, KubeObject item, ActionInput? input = null) =>
            ResourceActions.All.First(a => a.Id == id && a.AppliesTo(type, item)).Kubectl(type, item, input ?? new ActionInput());

        Assert.Equal("kubectl scale deployments.apps/web --replicas=5 -n shop", K("scale", Deployments, deployment, new ActionInput { Replicas = 5 }));
        Assert.Equal("kubectl rollout restart deployments.apps/web -n shop", K("restart", Deployments, deployment));
        Assert.Equal("kubectl rollout undo deployments.apps/web -n shop", K("rollback", Deployments, deployment));
        Assert.Equal("kubectl drain n1 --ignore-daemonsets --delete-emptydir-data", K("drain", Nodes, node, new ActionInput { DeleteEmptyDirData = true }));
        Assert.Equal("kubectl delete nodes/n1", K("delete", Nodes, node));
    }

    // ---------- execution ----------

    [Fact]
    public async Task Scale_PatchesTheScaleSubresource()
    {
        var api = new FakeKubeApi { OnPatch = _ => Json("{}") };

        var result = await Run("scale", Deployments, Deployment(), api, new ActionInput { Replicas = 5 });

        Assert.True(result.Success);
        var request = Assert.Single(api.Requests);
        Assert.Equal("PATCH /apis/apps/v1/namespaces/shop/deployments/web/scale?fieldManager=kubepilot", request.ToString());
        Assert.Equal(PatchTypes.MergePatch, request.ContentType);
        Assert.Equal(5, request.BodyJson.GetProperty("spec").GetProperty("replicas").GetInt32());
    }

    [Fact]
    public async Task Scale_DryRun_AddsTheQuery_AndNegativeIsRejected()
    {
        var api = new FakeKubeApi { OnPatch = _ => Json("{}") };

        var dry = await Run("scale", Deployments, Deployment(), api, new ActionInput { Replicas = 1 }, dryRun: true);
        var negative = await Run("scale", Deployments, Deployment(), api, new ActionInput { Replicas = -1 });

        Assert.EndsWith("&dryRun=All", api.Requests.Single().Path);
        Assert.Contains("dry run", dry.Message);
        Assert.False(negative.Success);
    }

    [Fact]
    public async Task Restart_SetsTheRestartedAtTemplateAnnotation()
    {
        var api = new FakeKubeApi { OnPatch = _ => Json("{}") };

        await Run("restart", Deployments, Deployment(), api);

        var annotations = api.Requests.Single().BodyJson.GetProperty("spec").GetProperty("template").GetProperty("metadata").GetProperty("annotations");
        Assert.True(DateTimeOffset.TryParse(annotations.GetProperty(RolloutRestartAction.Annotation).GetString(), out var at));
        Assert.True(DateTimeOffset.UtcNow - at < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Rollback_CopiesThePreviousRevisionsTemplate_WithoutTheHashLabel()
    {
        var api = new FakeKubeApi
        {
            OnGet = _ => Json("""
                {"items":[
                  {"metadata":{"name":"web-3","ownerReferences":[{"uid":"dep-uid"}],"annotations":{"deployment.kubernetes.io/revision":"3"}},
                   "spec":{"template":{"metadata":{"labels":{"app":"web","pod-template-hash":"c"}},"spec":{"containers":[{"name":"web","image":"web:3"}]}}}},
                  {"metadata":{"name":"web-2","ownerReferences":[{"uid":"dep-uid"}],"annotations":{"deployment.kubernetes.io/revision":"2"}},
                   "spec":{"template":{"metadata":{"labels":{"app":"web","pod-template-hash":"b"}},"spec":{"containers":[{"name":"web","image":"web:2"}]}}}},
                  {"metadata":{"name":"web-1","ownerReferences":[{"uid":"dep-uid"}],"annotations":{"deployment.kubernetes.io/revision":"1"}},
                   "spec":{"template":{"spec":{"containers":[{"name":"web","image":"web:1"}]}}}},
                  {"metadata":{"name":"other-9","ownerReferences":[{"uid":"someone-else"}],"annotations":{"deployment.kubernetes.io/revision":"2"}},
                   "spec":{"template":{"spec":{"containers":[{"name":"x","image":"wrong"}]}}}}
                ]}
                """),
            OnPatch = _ => Json("{}")
        };

        var result = await Run("rollback", Deployments, Deployment(revision: 3), api);

        Assert.True(result.Success, result.Message);
        Assert.Contains("revision 2", result.Message);
        Assert.Contains("web:2", result.Details!.Single());
        var patch = api.Requests.Single();
        Assert.Equal(PatchTypes.JsonPatch, patch.ContentType);
        var ops = patch.BodyJson;
        Assert.Equal("test", ops[0].GetProperty("op").GetString());
        Assert.Equal("50", ops[0].GetProperty("value").GetString());
        var template = ops[1].GetProperty("value");
        Assert.Equal("web:2", template.GetProperty("spec").GetProperty("containers")[0].GetProperty("image").GetString());
        Assert.False(template.GetProperty("metadata").GetProperty("labels").TryGetProperty("pod-template-hash", out _));
    }

    [Fact]
    public async Task Rollback_WithoutAnEarlierReplicaSet_Fails()
    {
        var api = new FakeKubeApi { OnGet = _ => Json("""{"items":[]}""") };

        var result = await Run("rollback", Deployments, Deployment(revision: 4), api);

        Assert.False(result.Success);
        Assert.Contains("no earlier revision", result.Message);
    }

    [Fact]
    public async Task TriggerCronJob_PostsAJobOwnedByTheCronJob()
    {
        var api = new FakeKubeApi();
        var cronJob = Obj("""
            {"metadata":{"name":"nightly","namespace":"ops","uid":"cj-uid"},
             "spec":{"schedule":"0 2 * * *","jobTemplate":{"metadata":{"labels":{"team":"ops"}},"spec":{"template":{"spec":{"restartPolicy":"Never","containers":[{"name":"job","image":"busybox"}]}}}}}}
            """, CronJobs);

        var result = await Run("trigger", CronJobs, cronJob, api);

        var request = api.Requests.Single();
        Assert.Equal("POST", request.Method);
        Assert.Equal("/apis/batch/v1/namespaces/ops/jobs?fieldManager=kubepilot", request.Path);
        var job = request.BodyJson;
        var metadata = job.GetProperty("metadata");
        Assert.StartsWith("nightly-manual-", metadata.GetProperty("name").GetString());
        Assert.Equal("manual", metadata.GetProperty("annotations").GetProperty("cronjob.kubernetes.io/instantiate").GetString());
        Assert.Equal("cj-uid", metadata.GetProperty("ownerReferences")[0].GetProperty("uid").GetString());
        Assert.Equal("ops", metadata.GetProperty("labels").GetProperty("team").GetString());
        Assert.Equal("Never", job.GetProperty("spec").GetProperty("template").GetProperty("spec").GetProperty("restartPolicy").GetString());
        Assert.StartsWith("/r/batch/v1/jobs?select=ops%2Fnightly-manual-", result.Navigate);
    }

    [Fact]
    public void JobNames_StayWithin63Characters()
    {
        var name = TriggerCronJobAction.JobName(new string('a', 70), "123456");

        Assert.True(name.Length <= 63);
        Assert.EndsWith("-manual-123456", name);
    }

    [Fact]
    public async Task Delete_UsesBackgroundPropagation_AndWeightyKindsNeedTypedConfirmation()
    {
        var api = new FakeKubeApi();
        var pod = Obj("""{"metadata":{"name":"web-1","namespace":"shop","ownerReferences":[{"kind":"ReplicaSet","controller":true}]}}""", Pods);
        var delete = ResourceActions.For(Pods, pod).Single(a => a.Id == "delete");

        await Run("delete", Pods, pod, api);

        var request = api.Requests.Single();
        Assert.Equal("DELETE /api/v1/namespaces/shop/pods/web-1", request.ToString());
        Assert.Equal("Background", request.BodyJson.GetProperty("propagationPolicy").GetString());
        Assert.Contains("replacement", delete.Describe(Pods, pod, new ActionInput()));
        Assert.False(delete.RequiresTypedConfirmation(Pods, pod));
        Assert.True(delete.RequiresTypedConfirmation(Namespaces, Obj("""{"metadata":{"name":"prod"}}""", Namespaces)));
    }

    [Fact]
    public async Task ApiErrors_BecomeFailedResults()
    {
        var api = new FakeKubeApi
        {
            OnPatch = _ => throw new KubeApiException(HttpStatusCode.Forbidden, "deployments.apps \"web\" is forbidden: User \"dev\" cannot patch resource")
        };

        var result = await Run("scale", Deployments, Deployment(), api, new ActionInput { Replicas = 3 });

        Assert.False(result.Success);
        Assert.Contains("forbidden", result.Message);
    }

    // ---------- drain ----------

    private static string Pod(string name, string extra = "", string owners = """[{"kind":"ReplicaSet","controller":true}]""") =>
        """{"metadata":{"name":"NAME","namespace":"default","ownerReferences":OWNERSEXTRA},"spec":{"nodeName":"n1"},"status":{"phase":"Running"}}"""
            .Replace("NAME", name).Replace("OWNERS", owners).Replace("EXTRA", extra);

    [Fact]
    public async Task Drain_CordonsThenEvictsFollowingKubectlRules()
    {
        var api = new FakeKubeApi
        {
            OnPatch = _ => Json("{}"),
            OnGet = path => Json($$"""
                {"items":[
                  {{Pod("app")}},
                  {{Pod("ds", owners: """[{"kind":"DaemonSet","controller":true}]""")}},
                  {{Pod("static", extra: ""","annotations":{"kubernetes.io/config.mirror":"x"}""", owners: "[]")}},
                  {{Pod("bare", owners: "[]")}},
                  {{Pod("cache").Replace("\"spec\":{\"nodeName\":\"n1\"}", "\"spec\":{\"nodeName\":\"n1\",\"volumes\":[{\"name\":\"tmp\",\"emptyDir\":{}}]}")}},
                  {{Pod("guarded")}}
                ]}
                """),
            OnPost = request => request.Path.Contains("/guarded/")
                ? throw new KubeApiException(HttpStatusCode.TooManyRequests, "Cannot evict pod as it would violate the pod's disruption budget.")
                : Json("{}")
        };
        var node = Obj("""{"metadata":{"name":"n1"}}""", Nodes);

        var result = await Run("drain", Nodes, node, api);

        var requests = api.Requests.ToList();
        Assert.Equal("PATCH /api/v1/nodes/n1?fieldManager=kubepilot", requests[0].ToString()); // cordon first
        Assert.True(requests[0].BodyJson.GetProperty("spec").GetProperty("unschedulable").GetBoolean());
        Assert.Equal("/api/v1/pods?fieldSelector=spec.nodeName%3Dn1", api.Gets.Single());
        Assert.Equal(
            ["POST /api/v1/namespaces/default/pods/app/eviction", "POST /api/v1/namespaces/default/pods/guarded/eviction"],
            requests.Skip(1).Select(r => r.ToString()));

        Assert.False(result.Success); // one eviction was blocked
        Assert.Contains("evicted 1 pod", result.Message);
        Assert.Contains("1 blocked", result.Message);
        Assert.Contains(result.Details!, d => d.StartsWith("default/ds: DaemonSet"));
        Assert.Contains(result.Details!, d => d.StartsWith("default/static: static pod"));
        Assert.Contains(result.Details!, d => d.StartsWith("default/bare: not managed"));
        Assert.Contains(result.Details!, d => d.StartsWith("default/cache: uses emptyDir"));
    }

    [Fact]
    public void Drain_OptionsAllowEmptyDirAndUnmanagedPods()
    {
        var unmanaged = Obj(Pod("bare", owners: "[]"), Pods);
        var withEmptyDir = Obj(Pod("cache").Replace("\"spec\":{\"nodeName\":\"n1\"}", "\"spec\":{\"volumes\":[{\"emptyDir\":{}}]}"), Pods);
        var finished = Obj(Pod("done", owners: "[]").Replace("Running", "Succeeded"), Pods);

        Assert.Null(DrainAction.SkipReason(unmanaged, new ActionInput { Force = true }));
        Assert.Null(DrainAction.SkipReason(withEmptyDir, new ActionInput { DeleteEmptyDirData = true }));
        Assert.Null(DrainAction.SkipReason(finished, new ActionInput())); // finished pods always go
    }

    [Fact]
    public async Task Drain_DryRun_DryRunsEverything()
    {
        var api = new FakeKubeApi { OnPatch = _ => Json("{}"), OnGet = _ => Json($$"""{"items":[{{Pod("app")}}]}""") };

        await Run("drain", Nodes, Obj("""{"metadata":{"name":"n1"}}""", Nodes), api, dryRun: true);

        Assert.All(api.Requests, r => Assert.Contains("dryRun=All", r.Path));
    }
}
