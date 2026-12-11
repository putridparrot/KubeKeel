using System.Net;
using System.Text.Json;
using KubeKeel.Api;
using KubeKeel.Insights;
using KubeKeel.Resources;

namespace KubeKeel.Core.Tests;

public class OomDiagnosisTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private static KubeObject Obj(string json, string kind) => new(JsonDocument.Parse(json).RootElement.Clone(), kind, "v1");

    /// <summary>A pod of ReplicaSet "rs-1" whose container "app" was OOMKilled (or not), running again since <paramref name="since"/>.</summary>
    private static KubeObject Pod(string name = "web-1", string resources = """{"limits":{"memory":"1Gi"},"requests":{"memory":"512Mi"}}""",
        string image = "example/web:1", string env = "[]", bool killed = true, string extraContainers = "", string qos = "Burstable",
        DateTimeOffset? since = null, string owner = "rs-1")
    {
        var started = (since ?? Now.AddMinutes(-10)).ToString("O");
        var last = killed ? "{\"terminated\":{\"reason\":\"OOMKilled\",\"exitCode\":137,\"finishedAt\":\"" + Now.AddMinutes(-10).ToString("O") + "\"}}" : "{}";
        return Obj(
            "{\"metadata\":{\"name\":\"" + name + "\",\"namespace\":\"shop\",\"ownerReferences\":[{\"kind\":\"ReplicaSet\",\"name\":\"web-abc\",\"uid\":\"" + owner + "\",\"controller\":true}]}," +
            "\"spec\":{\"nodeName\":\"node-1\",\"containers\":[{\"name\":\"app\",\"image\":\"" + image + "\",\"env\":" + env + ",\"resources\":" + resources + "}" + extraContainers + "]}," +
            "\"status\":{\"qosClass\":\"" + qos + "\",\"containerStatuses\":[{\"name\":\"app\",\"restartCount\":3," +
            "\"state\":{\"running\":{\"startedAt\":\"" + started + "\"}},\"lastState\":" + last + "}]}}", "Pod");
    }

    private static KubeObject Metrics(string memory) => Obj(
        "{\"metadata\":{\"name\":\"web-1\",\"namespace\":\"shop\"},\"containers\":[{\"name\":\"app\",\"usage\":{\"cpu\":\"10m\",\"memory\":\"" + memory + "\"}}]}",
        "PodMetrics");

    private static OomDiagnosis Analyze(KubeObject pod, string container = "app", KubeObject? metrics = null, IReadOnlyList<KubeObject>? siblings = null,
        KubeObject? node = null, IReadOnlyList<ClusterEvent>? nodeEvents = null) =>
        OomDiagnoser.Analyze(new OomInput(pod, container, Now)
        {
            PodMetrics = metrics, Siblings = siblings, Node = node, NodeEvents = nodeEvents ?? []
        });

    private static DiagnosisCause Cause(OomDiagnosis d, string id) => Assert.Single(d.Causes, c => c.Id == id);

    [Fact]
    public void NoLimit_TheNodeRanOut_AndTheFixIsALimit()
    {
        var d = Analyze(Pod(resources: "{}", qos: "BestEffort"), siblings: []);

        var cause = Cause(d, "node-out-of-memory");
        Assert.Equal(DiagnosisLikelihood.Likely, cause.Likelihood);
        Assert.True(cause.Actions.HasFlag(DiagnosisAction.RaiseLimit));
        Assert.Contains(d.Facts, f => f.Label == "memory limit" && f.Value == "none");
    }

    [Fact]
    public void ALimitAndANodeUnderPressure_SaysTheNodeWasShortToo_WithTheRequestGap()
    {
        var node = Obj("""{"metadata":{"name":"node-1"},"status":{"conditions":[{"type":"MemoryPressure","status":"True"}]}}""", "Node");
        var oom = new ClusterEvent("e", "Warning", "SystemOOM", "System OOM encountered, victim process: java", 1, Now.AddMinutes(-11), "v1", "Node", "node-1", null, "kubelet");

        var d = Analyze(Pod(resources: """{"limits":{"memory":"2Gi"},"requests":{"memory":"256Mi"}}"""), node: node, nodeEvents: [oom]);

        var cause = Cause(d, "node-short");
        Assert.Equal(DiagnosisLikelihood.Likely, cause.Likelihood);
        Assert.Contains(cause.Evidence, e => e.Contains("MemoryPressure"));
        Assert.Contains(cause.Evidence, e => e.Contains("SystemOOM"));
        Assert.Contains(cause.Evidence, e => e.Contains("well below its limit"));
        Assert.Contains(d.Events, e => e.Reason == "SystemOOM");
    }

    [Fact]
    public void JavaWithAHeapAsBigAsTheLimit_IsTheLikelyCause()
    {
        var d = Analyze(Pod(image: "eclipse-temurin:21-jre", env: """[{"name":"JAVA_OPTS","value":"-Xms512m -Xmx1g"}]"""));

        Assert.Equal(OomRuntime.Java, d.Runtime);
        var cause = Cause(d, "java-heap-too-big");
        Assert.Equal(DiagnosisLikelihood.Likely, cause.Likelihood);
        Assert.Contains("100% of the 1Gi limit", Assert.Single(cause.Evidence));
    }

    [Fact]
    public void JavaWithNoHeapSettings_PointsAtNativeMemory_WithAHeapDump()
    {
        var cause = Cause(Analyze(Pod(image: "openjdk:17")), "java-native");

        Assert.Equal(DiagnosisLikelihood.Possible, cause.Likelihood);
        Assert.True(cause.Actions.HasFlag(DiagnosisAction.HeapDump));
    }

    [Fact]
    public void DotNetHeapLimits_AreReadAsHex()
    {
        // 0x40000000 = 1Gi, the whole limit
        var d = Analyze(Pod(image: "mcr.microsoft.com/dotnet/aspnet:9.0", env: """[{"name":"DOTNET_GCHeapHardLimit","value":"0x40000000"}]"""));
        Assert.Equal(OomRuntime.DotNet, d.Runtime);
        Assert.Contains("1Gi, 100%", Assert.Single(Cause(d, "dotnet-heap-too-big").Evidence));

        // 0x50 = 80%: fine
        Assert.DoesNotContain(Analyze(Pod(env: """[{"name":"DOTNET_GCHeapHardLimitPercent","value":"50"}]""")).Causes, c => c.Id == "dotnet-heap-too-big");
    }

    [Fact]
    public void NodeAndGoLimits_AtTheContainerLimit_AreLikely()
    {
        Assert.Equal(DiagnosisLikelihood.Likely,
            Cause(Analyze(Pod(image: "node:22", env: """[{"name":"NODE_OPTIONS","value":"--max-old-space-size=1024"}]""")), "node-heap-too-big").Likelihood);
        Assert.Equal(DiagnosisLikelihood.Likely,
            Cause(Analyze(Pod(env: """[{"name":"GOMEMLIMIT","value":"1GiB"}]""")), "go-memlimit-too-big").Likelihood);
    }

    [Fact]
    public void ASettingFromAConfigMap_IsAGap_NotAGuess()
    {
        var d = Analyze(Pod(image: "openjdk:17", env: """[{"name":"JAVA_OPTS","valueFrom":{"configMapKeyRef":{"name":"jvm","key":"opts"}}}]"""));

        Assert.Contains(d.Gaps, g => g.Contains("JAVA_OPTS comes from a ConfigMap or Secret"));
    }

    [Fact]
    public void EveryReplicaKilled_NeedsMoreOrLeaks()
    {
        var d = Analyze(Pod(), siblings: [Pod("web-2"), Pod("web-3")]);

        var cause = Cause(d, "needs-more");
        Assert.Equal(DiagnosisLikelihood.Likely, cause.Likelihood);
        Assert.Contains("every replica (3)", Assert.Single(cause.Evidence));
        Assert.Equal(DiagnosisAction.RaiseLimit | DiagnosisAction.HeapDump, cause.Actions);
        Assert.Contains(d.Facts, f => f.Label == "replicas killed for memory" && f.Value == "3 of 3");
    }

    [Fact]
    public void OnlyThisReplica_IsSomethingItAloneWasDoing()
    {
        var d = Analyze(Pod(), siblings: [Pod("web-2", killed: false), Pod("web-3", killed: false), Pod("other", owner: "rs-2")]);

        Assert.Equal(DiagnosisLikelihood.Possible, Cause(d, "one-replica").Likelihood);
        Assert.Contains(d.Facts, f => f.Label == "replicas killed for memory" && f.Value == "1 of 3"); // the other ReplicaSet's pod isn't a replica of it
        Assert.DoesNotContain(d.Causes, c => c.Id == "needs-more");
    }

    [Fact]
    public void BackNearTheLimitSoonAfterARestart_IsLikely_EvenAlone()
    {
        var d = Analyze(Pod(), metrics: Metrics("900Mi"), siblings: []);

        var cause = Cause(d, "needs-more");
        Assert.Equal(DiagnosisLikelihood.Likely, cause.Likelihood);
        Assert.Contains("88% of its limit again, 10m after it was restarted", Assert.Single(cause.Evidence));
    }

    [Fact]
    public void LowUseForHours_IsASpike()
    {
        var d = Analyze(Pod(since: Now.AddHours(-5)), metrics: Metrics("200Mi"), siblings: [Pod("web-2"), Pod("web-3", killed: false)]);

        Assert.Equal(DiagnosisLikelihood.Possible, Cause(d, "spike").Likelihood);
    }

    [Fact]
    public void AnInjectedSidecar_IsSaidToBeSetByTheMesh_WithNoLimitFixOffered()
    {
        var mesh = """,{"name":"istio-proxy","image":"istio/proxyv2:1.24","resources":{"limits":{"memory":"128Mi"}}}""";
        var pod = Obj(Pod(extraContainers: mesh).Json.GetRawText().Replace("\"name\":\"app\",\"restartCount\"", "\"name\":\"istio-proxy\",\"restartCount\""), "Pod");

        var cause = Cause(Analyze(pod, "istio-proxy"), "injected-sidecar");

        Assert.Equal(DiagnosisLikelihood.Likely, cause.Likelihood);
        Assert.Equal(DiagnosisAction.None, cause.Actions);
    }

    [Fact]
    public void NothingPointingAnywhere_GivesNoCause_AndSaysWhy()
    {
        var d = Analyze(Pod(), siblings: []);

        Assert.Empty(d.Causes);
        Assert.Contains(d.Gaps, g => g.Contains("only replica"));
    }

    [Fact]
    public void LikelyCausesComeFirst()
    {
        var d = Analyze(Pod(image: "openjdk:17", env: """[{"name":"JAVA_OPTS","value":"-Xmx1g"}]"""), siblings: [Pod("web-2", killed: false)]);

        Assert.Equal(["java-heap-too-big", "one-replica"], d.Causes.Select(c => c.Id));
    }

    [Fact]
    public void Sizes_AsEachRuntimeWritesThem()
    {
        Assert.Equal(2m * 1024 * 1024 * 1024, OomDiagnoser.JavaSize("2", "g"));
        Assert.Equal(1048576m, OomDiagnoser.JavaSize("1048576", ""));
        Assert.Equal(900m * 1024 * 1024, OomDiagnoser.GoSize("900MiB"));
        Assert.Equal(123m, OomDiagnoser.GoSize("123"));
        Assert.Equal(75m, OomDiagnoser.Hex("0x4B"));
        Assert.Equal(75m, OomDiagnoser.Hex("4B"));
        Assert.Null(OomDiagnoser.Hex("lots"));
    }

    [Fact]
    public async Task Diagnose_ReadsWhatItCan_AndListsTheRestAsGaps()
    {
        var api = new FakeKubeApi
        {
            OnGet = path => path switch
            {
                _ when path.StartsWith("/api/v1/namespaces/shop/pods/web-1", StringComparison.Ordinal) => Pod().Json,
                _ when path.StartsWith("/api/v1/namespaces/shop/pods?", StringComparison.Ordinal) =>
                    JsonDocument.Parse($"{{\"items\":[{Pod().Json.GetRawText()},{Pod("web-2").Json.GetRawText()}]}}").RootElement.Clone(),
                _ when path.StartsWith("/api/v1/nodes/", StringComparison.Ordinal) => throw new KubeApiException(HttpStatusCode.Forbidden, "forbidden"),
                _ when path.Contains("/events", StringComparison.Ordinal) => JsonDocument.Parse("""{"items":[]}""").RootElement.Clone(),
                _ => throw new InvalidOperationException(path)
            }
        };

        var d = await OomDiagnoser.DiagnoseAsync(api, new DiscoveryResult([], []), Pod(), "app", Now);

        Assert.Contains(d.Gaps, g => g == "no permission to read its node");
        Assert.Contains(d.Gaps, g => g.Contains("metrics-server"));
        Assert.Equal("2 of 2", Assert.Single(d.Facts, f => f.Label == "replicas killed for memory").Value); // itself left out of the siblings
    }
}

public class OomLimitFixTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private static KubeObject Obj(string json, string kind, string apiVersion = "v1") => new(JsonDocument.Parse(json).RootElement.Clone(), kind, apiVersion);

    private static KubeObject Pod => Obj("""
        {"metadata":{"name":"web-1","namespace":"shop","ownerReferences":[{"kind":"ReplicaSet","name":"web-abc","uid":"rs-1","controller":true}]},
         "spec":{"containers":[{"name":"app","image":"a:1","resources":{"limits":{"memory":"1Gi"}}}]},
         "status":{"containerStatuses":[{"name":"app","restartCount":1,"lastState":{"terminated":{"reason":"OOMKilled"}}}]}}
        """, "Pod");

    private static readonly KubeObject ReplicaSet = Obj("""
        {"metadata":{"name":"web-abc","namespace":"shop","ownerReferences":[{"kind":"Deployment","name":"web","controller":true}]}}
        """, "ReplicaSet", "apps/v1");

    private static readonly KubeObject Deployment = Obj("""{"metadata":{"name":"web","namespace":"shop"}}""", "Deployment", "apps/v1");

    private static InsightRule OomRule => InsightRules.Load(null).Rules.Single(r => r.Id == "oom-killed");

    private static OomDiagnosis Diagnosis(params KubeObject[] controllers) =>
        OomDiagnoser.Analyze(new OomInput(Pod, "app", Now)) with { Controllers = controllers };

    [Fact]
    public void WithItsDeploymentRead_TheLimitFixGoesToTheDeployment()
    {
        var fix = OomDiagnoser.LimitFix(OomRule, Diagnosis(ReplicaSet, Deployment), Now);

        Assert.NotNull(fix);
        Assert.Equal("Deployment", InsightFixes.PatchedObject(fix!).Kind);
        Assert.Equal("1536Mi", fix.Suggestions["memory"]); // half as much again
    }

    [Fact]
    public void WithoutItsControllers_NoFixIsOffered()
    {
        Assert.Null(OomDiagnoser.LimitFix(OomRule, Diagnosis(), Now));
        Assert.Null(OomDiagnoser.LimitFix(OomRule, Diagnosis(ReplicaSet), Now)); // a ReplicaSet's Deployment would undo it
    }
}
