using System.Net;
using System.Text.Json;
using KubeKeel.Api;
using KubeKeel.Insights;
using KubeKeel.Resources;

namespace KubeKeel.Core.Tests;

public class CrashDiagnosisTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private static KubeObject Obj(string json, string kind, string apiVersion = "v1") => new(JsonDocument.Parse(json).RootElement.Clone(), kind, apiVersion);

    private static string Q(string s) => JsonSerializer.Serialize(s);

    /// <summary>A pod of ReplicaSet web-abc whose container "app" last ended as given, after running for <paramref name="ran"/>.</summary>
    private static KubeObject Pod(int exitCode = 1, string reason = "Error", string? message = null, TimeSpan? ran = null,
        string container = """{"name":"app","image":"shop/web:2"}""", string podSecurity = "{}")
    {
        var finished = Now.AddMinutes(-1);
        var started = finished - (ran ?? TimeSpan.FromSeconds(5));
        var terminated = "{\"exitCode\":" + exitCode + ",\"reason\":" + Q(reason) + (message is null ? "" : ",\"message\":" + Q(message)) +
                         ",\"startedAt\":" + Q(started.ToString("O")) + ",\"finishedAt\":" + Q(finished.ToString("O")) + "}";
        return Obj(
            "{\"metadata\":{\"name\":\"web-abc-x1\",\"namespace\":\"shop\",\"ownerReferences\":[{\"kind\":\"ReplicaSet\",\"name\":\"web-abc\",\"uid\":\"rs-3\",\"controller\":true}]}," +
            "\"spec\":{\"securityContext\":" + podSecurity + ",\"containers\":[" + container + "]}," +
            "\"status\":{\"containerStatuses\":[{\"name\":\"app\",\"restartCount\":7,\"state\":{\"waiting\":{\"reason\":\"CrashLoopBackOff\"}},\"lastState\":{\"terminated\":" + terminated + "}}]}}",
            "Pod");
    }

    private static ClusterEvent Event(string reason, string message, int count = 1) =>
        new($"e-{reason}-{message.GetHashCode()}", "Warning", reason, message, count, Now.AddMinutes(-2), "v1", "Pod", "web-abc-x1", "shop", "kubelet");

    private static CrashDiagnosis Analyze(KubeObject pod, IReadOnlyList<string>? log = null, IReadOnlyList<ClusterEvent>? events = null,
        IReadOnlyList<KubeObject>? controllers = null, IReadOnlyList<KubeObject>? replicaSets = null) =>
        CrashDiagnoser.Analyze(new CrashInput(pod, "app", Now)
        {
            Log = log ?? [], PodEvents = events ?? [], Controllers = controllers ?? [], ReplicaSets = replicaSets
        });

    private static DiagnosisCause Cause(CrashDiagnosis d, string id) => Assert.Single(d.Causes, c => c.Id == id);

    [Fact]
    public void ExitingCleanly_IsACommandThatEnds_NotACrash()
    {
        var d = Analyze(Pod(exitCode: 0, reason: "Completed", container: """{"name":"app","image":"a:1","command":["sh","-c","./start.sh &"]}"""));

        var cause = Cause(d, "exits-cleanly");
        Assert.Equal(DiagnosisLikelihood.Likely, cause.Likelihood);
        Assert.Contains("its command: sh -c ./start.sh &", cause.Evidence);
        Assert.Contains(d.Facts, f => f.Label == "last exit code" && f.Value == "0 (finished without an error)");
    }

    [Fact]
    public void ACommandThatIsntThere_OrIsForAnotherCpu_IsSaidPlainly()
    {
        Assert.Equal(DiagnosisLikelihood.Likely, Cause(Analyze(Pod(exitCode: 127)), "command-not-found").Likelihood);

        var arch = Analyze(Pod(exitCode: 128, reason: "StartError", message: "exec /app/server: exec format error"));
        Assert.Contains("exec format error", Assert.Single(Cause(arch, "wrong-architecture").Evidence));
        Assert.DoesNotContain(arch.Causes, c => c.Id == "command-not-found");
    }

    [Fact]
    public void KilledForMemory_IsLeftToTheMemoryDiagnosis()
    {
        var d = Analyze(Pod(exitCode: 137, reason: "OOMKilled"), log: ["java.lang.OutOfMemoryError: Java heap space"]);

        var cause = Assert.Single(d.Causes);
        Assert.Equal("oom", cause.Id);
        Assert.Equal(DiagnosisAction.OomDiagnosis, cause.Actions);
    }

    [Fact]
    public void ALivenessProbeThatKillsItBeforeItsStarted_SaysUseAStartupProbe()
    {
        var probe = """{"httpGet":{"path":"/healthz","port":8080},"initialDelaySeconds":5,"periodSeconds":10,"failureThreshold":3}""";
        var d = Analyze(Pod(exitCode: 137, ran: TimeSpan.FromSeconds(36), container: "{\"name\":\"app\",\"image\":\"a:1\",\"livenessProbe\":" + probe + "}"),
            events:
            [
                Event("Unhealthy", "Liveness probe failed: Get \"http://10.1.0.7:8080/healthz\": dial tcp 10.1.0.7:8080: connect: connection refused", 21),
                Event("Killing", "Container app failed liveness probe, will be restarted", 7)
            ]);

        var cause = Cause(d, "liveness-before-started");
        Assert.Equal(DiagnosisLikelihood.Likely, cause.Likelihood);
        Assert.Contains(cause.Evidence, e => e.Contains("restarted it 7 times"));
        Assert.Contains(cause.Evidence, e => e.Contains("GET /healthz on port 8080") && e.Contains("about 35s"));
        Assert.Contains("startupProbe", cause.Fix);
        Assert.DoesNotContain(d.Causes, c => c.Id == "sigkill"); // the probe is why it's 137
    }

    [Fact]
    public void KilledBeforeStarting_CountsTheTimeItsGivenToStop()
    {
        // as seen on a real cluster: the probe gives up after 20s, but a process that ignores SIGTERM (PID 1) lasts
        // until the 30s grace period ends, so the run is 45s
        var probe = """{"httpGet":{"path":"/","port":8080},"initialDelaySeconds":5,"periodSeconds":5,"failureThreshold":3}""";
        var d = Analyze(Pod(exitCode: 137, ran: TimeSpan.FromSeconds(45), container: "{\"name\":\"app\",\"image\":\"a:1\",\"livenessProbe\":" + probe + "}"),
            events:
            [
                Event("Unhealthy", "Liveness probe failed: Get \"http://10.1.19.216:8080/\": dial tcp 10.1.19.216:8080: connect: connection refused", 12),
                Event("Killing", "Container app failed liveness probe, will be restarted", 4)
            ]);

        Assert.Contains("plus the 30s it's given to stop", Cause(d, "liveness-before-started").Evidence[^1]);
    }

    [Fact]
    public void ALivenessProbeFailingWhileItRuns_IsTheProbe_NotStartup()
    {
        var d = Analyze(Pod(exitCode: 137, ran: TimeSpan.FromMinutes(40), container: """{"name":"app","image":"a:1","livenessProbe":{"httpGet":{"path":"/health","port":80}}}"""),
            events:
            [
                Event("Unhealthy", "Liveness probe failed: HTTP probe failed with statuscode: 503"),
                Event("Killing", "Container app failed liveness probe, will be restarted")
            ]);

        Assert.Contains("statuscode: 503", Cause(d, "liveness-probe").Evidence[1]);
        Assert.DoesNotContain(d.Causes, c => c.Id == "liveness-before-started");
    }

    [Theory]
    [InlineData("dial tcp 10.96.14.2:5432: connect: connection refused", "cant-connect", "It can't connect to 10.96.14.2:5432")]
    [InlineData("dial tcp: lookup postgres.shop on 10.96.0.10:53: no such host", "cant-resolve", "It can't resolve postgres.shop")]
    [InlineData("OSError: [Errno 30] Read-only file system: '/app/cache'", "read-only", "It writes where the filesystem is read-only")]
    [InlineData("Error: listen EADDRINUSE: address already in use :::8080", "port-in-use", "Its port is already taken")]
    [InlineData("Exception in thread \"main\" java.lang.OutOfMemoryError: Java heap space", "heap", "It runs out of its own heap")]
    [InlineData("FATAL:  password authentication failed for user \"shop\"", "credentials", "Something it signs in to refuses it")]
    [InlineData("FileNotFoundError: [Errno 2] No such file or directory: '/etc/shop/config.yaml'", "missing-file", "A file it needs isn't there (/etc/shop/config.yaml)")]
    public void WhatItLoggedLast_SaysWhy(string line, string id, string title)
    {
        var d = Analyze(Pod(), log: ["starting up", "loading configuration", line, "exiting"]);

        var cause = Cause(d, id);
        Assert.Equal(title, cause.Title);
        Assert.True(cause.Actions.HasFlag(DiagnosisAction.Logs));
        Assert.Contains(line, d.MatchedLines);
    }

    [Fact]
    public void MissingConfiguration_NamesTheSetting_AndWhetherItsInTheEnvironment()
    {
        var d = Analyze(Pod(container: """{"name":"app","image":"a:1","env":[{"name":"PORT","value":"8080"}]}"""),
            log: ["Error: environment variable DATABASE_URL is not set"]);

        var cause = Cause(d, "missing-config");
        Assert.Equal("Configuration it needs is missing (DATABASE_URL)", cause.Title);
        Assert.Contains("DATABASE_URL isn't set in the container's environment", cause.Evidence);

        // an ordinary sentence isn't a setting's name
        Assert.DoesNotContain(Analyze(Pod(), log: ["the value is required"]).Causes, c => c.Id == "missing-config");
    }

    [Fact]
    public void AReadOnlyFilesystem_IsBackedByItsSecurityContext()
    {
        var d = Analyze(Pod(container: """{"name":"app","image":"a:1","securityContext":{"readOnlyRootFilesystem":true}}""", podSecurity: """{"runAsUser":1000}"""),
            log: ["mkdir: can't create directory '/var/cache/app': Read-only file system"]);

        Assert.Contains("it runs with a read-only root filesystem, user 1000", Cause(d, "read-only").Evidence);
    }

    [Fact]
    public void NothingTelling_IsAnErrorExit_WithItsLastLine()
    {
        var d = Analyze(Pod(exitCode: 3), log: ["warming caches", "something went sideways", ""]);

        var cause = Cause(d, "exits-with-error");
        Assert.Equal(DiagnosisLikelihood.Possible, cause.Likelihood);
        Assert.Contains("something went sideways", cause.Evidence[0]);
    }

    [Fact]
    public void BrokenByTheLatestRollout_WhileThePreviousStillRuns_OffersARollback()
    {
        var rs3 = Obj("{\"metadata\":{\"name\":\"web-abc\",\"namespace\":\"shop\",\"uid\":\"rs-3\",\"creationTimestamp\":" + Q(Now.AddMinutes(-20).ToString("O")) +
                      ",\"annotations\":{\"deployment.kubernetes.io/revision\":\"3\"},\"ownerReferences\":[{\"kind\":\"Deployment\",\"name\":\"web\",\"uid\":\"d-1\",\"controller\":true}]}," +
                      "\"spec\":{\"template\":{\"spec\":{\"containers\":[{\"name\":\"app\",\"image\":\"shop/web:2\",\"env\":[{\"name\":\"CACHE\",\"value\":\"redis\"}]}]}}},\"status\":{\"readyReplicas\":0}}",
            "ReplicaSet", "apps/v1");
        var rs2 = Obj("{\"metadata\":{\"name\":\"web-old\",\"namespace\":\"shop\",\"uid\":\"rs-2\",\"annotations\":{\"deployment.kubernetes.io/revision\":\"2\"}}," +
                      "\"spec\":{\"template\":{\"spec\":{\"containers\":[{\"name\":\"app\",\"image\":\"shop/web:1\"}]}}},\"status\":{\"readyReplicas\":2}}",
            "ReplicaSet", "apps/v1");
        var deployment = Obj("""{"metadata":{"name":"web","namespace":"shop","uid":"d-1"}}""", "Deployment", "apps/v1");

        var d = Analyze(Pod(), controllers: [rs3, deployment], replicaSets: [rs2, rs3]);

        var cause = Cause(d, "rollout");
        Assert.Equal(DiagnosisLikelihood.Likely, cause.Likelihood);
        Assert.Equal("It broke with the latest rollout (revision 3)", cause.Title);
        Assert.Contains("the image changed: shop/web:1 → shop/web:2", cause.Evidence);
        Assert.Contains("its environment changed: added CACHE", cause.Evidence);
        Assert.Contains("revision 2 still has 2 ready pods: that version runs", cause.Evidence);
        Assert.Equal(DiagnosisAction.Rollback, cause.Actions);
        Assert.Same(deployment, d.Deployment);
    }

    [Fact]
    public void AnOldRevision_WithNothingRunningToCompare_IsntBlamed()
    {
        var rs3 = Obj("{\"metadata\":{\"name\":\"web-abc\",\"creationTimestamp\":" + Q(Now.AddDays(-3).ToString("O")) +
                      ",\"annotations\":{\"deployment.kubernetes.io/revision\":\"3\"}},\"spec\":{\"template\":{\"spec\":{\"containers\":[{\"name\":\"app\",\"image\":\"a:2\"}]}}}}",
            "ReplicaSet", "apps/v1");
        var rs2 = Obj("""{"metadata":{"name":"web-old","annotations":{"deployment.kubernetes.io/revision":"2"}},"spec":{"template":{"spec":{"containers":[{"name":"app","image":"a:1"}]}}}}""",
            "ReplicaSet", "apps/v1");
        var deployment = Obj("""{"metadata":{"name":"web","uid":"d-1"}}""", "Deployment", "apps/v1");

        Assert.DoesNotContain(Analyze(Pod(), controllers: [rs3, deployment], replicaSets: [rs2, rs3]).Causes, c => c.Id == "rollout");
    }

    [Theory]
    [InlineData(137, "killed by SIGKILL")]
    [InlineData(143, "killed by SIGTERM")]
    [InlineData(127, "command not found")]
    [InlineData(1, "an error")]
    public void ExitCodes_AreExplained(int code, string meaning) => Assert.Equal(meaning, CrashDiagnoser.ExitMeaning(code));

    [Fact]
    public async Task Diagnose_SaysWhatItCouldntRead()
    {
        var api = new FakeKubeApi
        {
            OnGet = path => path.Contains("/events", StringComparison.Ordinal)
                ? throw new KubeApiException(HttpStatusCode.Forbidden, "forbidden")
                : Pod().Json,
            OnStreamOpen = _ => new KubeApiException(HttpStatusCode.BadRequest, "previous terminated container not found")
        };

        var d = await CrashDiagnoser.DiagnoseAsync(api, new DiscoveryResult([], []), Pod(), "app", Now);

        Assert.Contains(d.Gaps, g => g.Contains("events"));
        Assert.Contains(d.Gaps, g => g.Contains("logged nothing"));
        Assert.Contains(d.Causes, c => c.Id == "exits-with-error");
    }
}
