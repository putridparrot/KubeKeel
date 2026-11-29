using System.Text;
using KubeKeel.Api;
using KubeKeel.Helm;
using KubeKeel.Insights;
using KubeKeel.Resources;

namespace KubeKeel.Core.Tests;

public class HelmDiagnosisTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private const string Manifest = """
        apiVersion: v1
        kind: Service
        metadata:
          name: web
        ---
        apiVersion: apps/v1
        kind: Deployment
        metadata:
          name: web
        """;

    private static HelmRelease Release(string status = "failed", string? description = null, int revision = 2, DateTimeOffset? lastDeployed = null,
        IReadOnlyList<HelmHook>? hooks = null) =>
        new("web", "shop", revision, status, "web", "1.2.0", "1.0", Now.AddDays(-1), lastDeployed ?? Now.AddMinutes(-3), description, null, "", Manifest, "Secret", $"sh.helm.release.v1.web.v{revision}")
        {
            Hooks = hooks ?? []
        };

    [Theory]
    [InlineData("Upgrade \"web\" failed: timed out waiting for the condition", "didn't become ready in time")]
    [InlineData("Upgrade \"web\" failed: context deadline exceeded", "didn't become ready in time")]
    [InlineData("Upgrade \"web\" failed: post-upgrade hooks failed: job failed: BackoffLimitExceeded", "A hook failed")]
    [InlineData("Upgrade \"web\" failed: another operation (install/upgrade/rollback) is in progress", "Another Helm operation")]
    [InlineData("Upgrade \"web\" failed: cannot patch \"web\" with kind Deployment: spec.selector: Invalid value: field is immutable", "can't be changed")]
    [InlineData("rendered manifests contain a resource that already exists. Unable to continue with install: Service \"web\" ... invalid ownership metadata", "already exists")]
    [InlineData("unable to build kubernetes objects from release manifest: resource mapping not found ... no matches for kind \"PodDisruptionBudget\" in version \"policy/v1beta1\"", "doesn't know one of its kinds")]
    [InlineData("admission webhook \"validation.gatekeeper.sh\" denied the request: [require-labels] missing label team", "A policy refused it")]
    [InlineData("pods \"web-1\" is forbidden: exceeded quota: compute, requested: limits.memory=1Gi", "quota is used up")]
    [InlineData("something nobody has seen before", "Failed")]
    public void HelmsMessage_IsReadForWhatItMeans(string description, string headline) =>
        Assert.Contains(headline, HelmDiagnoser.Explain(Release(description: description), Now).Headline);

    [Fact]
    public void Pending_IsBusy_ThenStuck()
    {
        Assert.Contains("still working", HelmDiagnoser.Explain(Release("pending-upgrade", lastDeployed: Now.AddMinutes(-2)), Now).Headline);

        var stuck = HelmDiagnoser.Explain(Release("pending-upgrade", lastDeployed: Now.AddHours(-3)), Now);
        Assert.Equal("Stuck in pending-upgrade", stuck.Headline);
        Assert.Contains("3h ago", stuck.Explanation);
    }

    [Fact]
    public void Hooks_AreDecoded_WithHowTheyLastRan()
    {
        var json = """
            {"name":"web","namespace":"shop","version":3,"info":{"status":"failed"},"chart":{"metadata":{"name":"web"}},"manifest":"",
             "hooks":[{"name":"web-migrate","kind":"Job","events":["pre-upgrade"],"last_run":{"phase":"Failed","started_at":"2026-11-29T11:58:00Z"}},
                      {"name":"web-test","kind":"Pod","events":["test"]}]}
            """;

        var release = HelmReleases.Decode(Convert.ToBase64String(Encoding.UTF8.GetBytes(json)), "Secret", "x");

        Assert.Equal(2, release.Hooks.Count);
        Assert.True(release.Hooks[0].Failed);
        Assert.Equal(["pre-upgrade"], release.Hooks[0].Events);
        Assert.Equal("Unknown", release.Hooks[1].Phase);
    }

    [Fact]
    public void NextSteps_OfferTheLastGoodRevision_OrSayThereIsNone()
    {
        var failed = Release(description: "timed out waiting for the condition");
        var good = Release("superseded", revision: 1);

        Assert.Contains(HelmDiagnoser.NextSteps(failed, HelmDiagnoser.Explain(failed, Now), [], good, Now), s => s.Contains("roll back to revision 1"));

        var first = Release(description: "timed out", revision: 1);
        Assert.Contains(HelmDiagnoser.NextSteps(first, HelmDiagnoser.Explain(first, Now), [], null, Now), s => s.Contains("first install"));
    }

    [Fact]
    public void TheFailingContainer_IsTheOneThatRestarted_OrIsntReady()
    {
        var pod = new KubeObject(FakeKubeApi.Json("""
            {"kind":"Pod","metadata":{"name":"p"},"status":{"containerStatuses":[
              {"name":"sidecar","ready":true,"restartCount":0},
              {"name":"app","ready":false,"restartCount":4,"state":{"waiting":{"reason":"CrashLoopBackOff"}}}]}}
            """));

        Assert.Equal(("app", true), HelmDiagnoser.FailingContainer(pod));
    }

    [Fact]
    public async Task Diagnose_FindsTheCrashingPod_WithItsLogs_AndTheRollback()
    {
        var api = new FakeKubeApi
        {
            OnGet = path => path switch
            {
                "/api/v1/namespaces/shop/services/web" => FakeKubeApi.Json("""{"kind":"Service","metadata":{"name":"web","namespace":"shop"}}"""),
                "/apis/apps/v1/namespaces/shop/deployments/web" => FakeKubeApi.Json("""
                    {"kind":"Deployment","metadata":{"name":"web","namespace":"shop"},
                     "spec":{"replicas":1,"selector":{"matchLabels":{"app":"web"}}},
                     "status":{"replicas":1,"unavailableReplicas":1,"conditions":[{"type":"Available","status":"False"}]}}
                    """),
                _ when path.StartsWith("/api/v1/namespaces/shop/pods?labelSelector=app%3Dweb", StringComparison.Ordinal) => FakeKubeApi.Json("""
                    {"items":[{"kind":"Pod","metadata":{"name":"web-7d4-x","namespace":"shop"},
                      "status":{"phase":"Running","containerStatuses":[{"name":"app","ready":false,"restartCount":6,
                        "state":{"waiting":{"reason":"CrashLoopBackOff"}},"lastState":{"terminated":{"exitCode":1}}}]}}]}
                    """),
                _ when path.StartsWith("/api/v1/namespaces/shop/events", StringComparison.Ordinal) => FakeKubeApi.Json("""
                    {"items":[
                      {"metadata":{"name":"e1","namespace":"shop"},"type":"Warning","reason":"BackOff","message":"Back-off restarting failed container",
                       "involvedObject":{"kind":"Pod","name":"web-7d4-x"},"lastTimestamp":"2026-11-29T11:59:00Z"},
                      {"metadata":{"name":"e2","namespace":"shop"},"type":"Warning","reason":"Unrelated","involvedObject":{"kind":"Pod","name":"other-1"}}]}
                    """),
                _ => throw new KubeApiException(System.Net.HttpStatusCode.NotFound, $"no {path}")
            }
        };

        var discovery = new DiscoveryResult(
        [
            new ResourceType { Group = "", Version = "v1", Kind = "Service", Plural = "services", Namespaced = true, Verbs = ["get", "list"] },
            new ResourceType { Group = "apps", Version = "v1", Kind = "Deployment", Plural = "deployments", Namespaced = true, Verbs = ["get", "list"] },
            new ResourceType { Group = "", Version = "v1", Kind = "Pod", Plural = "pods", Namespaced = true, Verbs = ["get", "list"] }
        ], []);

        var history = new HelmReleaseHistory(Release(description: "Upgrade \"web\" failed: timed out waiting for the condition"),
            [Release(description: "timed out"), Release("superseded", revision: 1)]);

        var diagnosing = HelmDiagnoser.DiagnoseAsync(api, discovery, history, InsightRules.Load(null).Rules, Now);
        var logs = await api.NextStreamAsync();
        Assert.Contains("pods/web-7d4-x/log?container=app&tailLines=15&previous=true", logs.Path);
        logs.Send("Unhandled exception: missing ConnectionStrings__Db");
        logs.Lines.Writer.Complete();

        var diagnosis = await diagnosing;

        Assert.Equal("Its objects didn't become ready in time", diagnosis.Explanation.Headline);
        var pod = diagnosis.Causes.First();
        Assert.Equal(("Pod", "web-7d4-x"), (pod.Kind, pod.Name));
        Assert.Contains(pod.Details, d => d.Contains("keeps crashing"));
        Assert.Equal(["Unhandled exception: missing ConnectionStrings__Db"], pod.LogTail);
        Assert.Contains(diagnosis.Causes, c => c.Kind == "Deployment");
        Assert.Equal("BackOff", Assert.Single(diagnosis.Events).Reason); // only its own objects' events
        Assert.Equal(1, diagnosis.RollbackTo?.Revision);
        Assert.False(diagnosis.Healthy);
    }

    [Fact]
    public async Task AFailedHookThatsGone_IsStillReported()
    {
        var api = new FakeKubeApi { OnGet = path => path.Contains("/events") ? FakeKubeApi.Json("""{"items":[]}""") : throw new KubeApiException(System.Net.HttpStatusCode.NotFound, "gone") };
        var discovery = new DiscoveryResult([new ResourceType { Group = "batch", Version = "v1", Kind = "Job", Plural = "jobs", Namespaced = true, Verbs = ["get", "list"] }], []);
        var release = Release(description: "post-upgrade hooks failed: job failed: BackoffLimitExceeded",
            hooks: [new HelmHook("web-migrate", "Job", ["post-upgrade"], "Failed", null, null)]);

        var diagnosis = await HelmDiagnoser.DiagnoseAsync(api, discovery, new HelmReleaseHistory(release, [release]), [], Now);

        var hook = Assert.Single(diagnosis.Causes);
        Assert.Equal("web-migrate", hook.Name);
        Assert.Contains("post-upgrade hook failed", hook.Summary);
        Assert.Contains(hook.Details, d => d.Contains("hook-delete-policy"));
    }
}
