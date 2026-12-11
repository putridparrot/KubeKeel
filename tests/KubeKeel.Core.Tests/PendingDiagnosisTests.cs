using System.Net;
using System.Text.Json;
using KubeKeel.Api;
using KubeKeel.Insights;
using KubeKeel.Resources;

namespace KubeKeel.Core.Tests;

public class PendingDiagnosisTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private static KubeObject Obj(string json, string kind, string apiVersion = "v1") => new(JsonDocument.Parse(json).RootElement.Clone(), kind, apiVersion);

    private static string Q(string s) => JsonSerializer.Serialize(s);

    /// <summary>An unscheduled pod the scheduler said <paramref name="message"/> about.</summary>
    private static KubeObject Unscheduled(string message, string memory = "2Gi", string extraSpec = "") => Obj(
        "{\"metadata\":{\"name\":\"web-1\",\"namespace\":\"shop\",\"creationTimestamp\":" + Q(Now.AddMinutes(-20).ToString("O")) + "}," +
        "\"spec\":{" + extraSpec + "\"containers\":[{\"name\":\"app\",\"image\":\"a:1\",\"resources\":{\"requests\":{\"cpu\":\"500m\",\"memory\":\"" + memory + "\"}}}]}," +
        "\"status\":{\"phase\":\"Pending\",\"conditions\":[{\"type\":\"PodScheduled\",\"status\":\"False\",\"reason\":\"Unschedulable\",\"message\":" + Q(message) + "}]}}",
        "Pod");

    private static KubeObject Node(string name, string memory = "4Gi", string labels = "{}", bool cordoned = false) => Obj(
        "{\"metadata\":{\"name\":\"" + name + "\",\"labels\":" + labels + "},\"spec\":{" + (cordoned ? "\"unschedulable\":true" : "") + "}," +
        "\"status\":{\"allocatable\":{\"cpu\":\"4\",\"memory\":\"" + memory + "\"}}}", "Node");

    private static KubeObject Running(string node, string memory) => Obj(
        "{\"metadata\":{\"name\":\"p-" + node + "-" + memory + "\"},\"spec\":{\"nodeName\":\"" + node + "\",\"containers\":[{\"name\":\"c\",\"resources\":{\"requests\":{\"memory\":\"" + memory + "\"}}}]}," +
        "\"status\":{\"phase\":\"Running\"}}", "Pod");

    private static DiagnosisCause Cause(PendingDiagnosis d, string id) => Assert.Single(d.Causes, c => c.Id == id);

    private static PendingDiagnosis Analyze(KubeObject pod, IReadOnlyList<KubeObject>? nodes = null, IReadOnlyList<KubeObject>? pods = null,
        IReadOnlyList<ClusterEvent>? events = null, IReadOnlyDictionary<string, KubeObject?>? claims = null,
        IReadOnlyDictionary<string, KubeObject?>? classes = null, int? replicas = null) =>
        PendingDiagnoser.Analyze(new PendingInput(pod, Now)
        {
            Nodes = nodes, ScheduledPods = pods, PodEvents = events ?? [], Claims = claims ?? new Dictionary<string, KubeObject?>(),
            StorageClasses = classes ?? new Dictionary<string, KubeObject?>(), Replicas = replicas
        });

    [Fact]
    public void TheSchedulersMessage_IsReadAsItsReasons()
    {
        var (total, reasons) = PendingDiagnoser.ParseScheduler(
            "0/3 nodes are available: 1 node(s) had untolerated taint {node-role.kubernetes.io/control-plane: }, 2 Insufficient memory. " +
            "preemption: 0/3 nodes are available: 1 Preemption is not helpful for scheduling, 2 No preemption victims found for incoming pod.");

        Assert.Equal(3, total);
        Assert.Equal(
            [new PendingDiagnoser.SchedulerReason(1, "node(s) had untolerated taint {node-role.kubernetes.io/control-plane: }"), new PendingDiagnoser.SchedulerReason(2, "Insufficient memory")],
            reasons);

        var (_, uncounted) = PendingDiagnoser.ParseScheduler("0/1 nodes are available: pod has unbound immediate PersistentVolumeClaims. preemption: 0/1 nodes are available: 1 Preemption is not helpful for scheduling.");
        Assert.Equal([new PendingDiagnoser.SchedulerReason(null, "pod has unbound immediate PersistentVolumeClaims")], uncounted);

        Assert.Empty(PendingDiagnoser.ParseScheduler("something else entirely").Reasons);
    }

    [Fact]
    public void ANewerSchedulersMessage_WithMoreBeforePreemption_ReadsTheSame()
    {
        // word for word from a Docker Desktop cluster
        var (total, reasons) = PendingDiagnoser.ParseScheduler(
            "0/1 nodes are available: 1 Insufficient memory. no new claims to deallocate, preemption: 0/1 nodes are available: 1 Preemption is not helpful for scheduling.");

        Assert.Equal(1, total);
        Assert.Equal([new PendingDiagnoser.SchedulerReason(1, "Insufficient memory")], reasons);

        var d = Analyze(Unscheduled("0/1 nodes are available: 1 Insufficient memory. no new claims to deallocate, preemption: 0/1 nodes are available: 1 Preemption is not helpful for scheduling.", memory: "64Gi"),
            nodes: [Node("docker-desktop", memory: "7.6Gi")], pods: []);
        var cause = Cause(d, "insufficient-memory");
        Assert.Equal("Not enough memory free on any node", cause.Title);
        Assert.Contains("no node is that big at all: it can't run here even on an empty node", cause.Evidence);

        var (_, gpu) = PendingDiagnoser.ParseScheduler("0/2 nodes are available: 2 Insufficient nvidia.com/gpu.");
        Assert.Equal("Insufficient nvidia.com/gpu", Assert.Single(gpu).Text);
    }

    [Fact]
    public void NotEnoughMemory_SaysWhatItAsksFor_AgainstTheMostFree()
    {
        var d = Analyze(Unscheduled("0/2 nodes are available: 2 Insufficient memory."),
            nodes: [Node("n1"), Node("n2")], pods: [Running("n1", "3Gi"), Running("n2", "3.5Gi")]);

        var cause = Cause(d, "insufficient-memory");
        Assert.Equal("Not enough memory free on any nodes", cause.Title);
        Assert.Contains("it asks for 2Gi of memory", cause.Evidence);
        Assert.Contains("the most free on any node: 1Gi on n1 (of 4Gi it offers pods)", cause.Evidence);
        Assert.DoesNotContain(cause.Evidence, e => e.Contains("that big"));
    }

    [Fact]
    public void BiggerThanAnyNode_SaysItCantRunEvenOnAnEmptyOne()
    {
        var d = Analyze(Unscheduled("0/1 nodes are available: 1 Insufficient memory.", memory: "8Gi"), nodes: [Node("n1")], pods: []);

        Assert.Contains("no node is that big at all: it can't run here even on an empty node", Cause(d, "insufficient-memory").Evidence);
    }

    [Fact]
    public void EveryReasonIsACause_TheOneOnMostNodesFirst()
    {
        var d = Analyze(Unscheduled("0/3 nodes are available: 1 node(s) had untolerated taint {node-role.kubernetes.io/control-plane: }, 2 Insufficient memory."));

        Assert.Equal(["insufficient-memory", "taint"], d.Causes.Select(c => c.Id));
        var taint = Cause(d, "taint");
        Assert.Equal(DiagnosisLikelihood.Possible, taint.Likelihood); // on one node of three: the others fail for memory
        Assert.Contains(taint.Evidence, e => e.Contains("control plane's own taint"));
    }

    [Fact]
    public void ANodeSelector_NothingMatches_SaysWhatTheNodesHave()
    {
        var d = Analyze(Unscheduled("0/2 nodes are available: 2 node(s) didn't match Pod's node affinity/selector.", extraSpec: "\"nodeSelector\":{\"disktype\":\"ssd\"},"),
            nodes: [Node("n1", labels: """{"disktype":"hdd"}"""), Node("n2", labels: """{"disktype":"hdd"}""")]);

        var cause = Cause(d, "node-selector");
        Assert.Contains("its nodeSelector: disktype=ssd", cause.Evidence);
        Assert.Contains("no node has disktype=ssd; nodes have disktype=hdd", cause.Evidence);
    }

    [Fact]
    public void AntiAffinity_WithMoreReplicasThanNodes()
    {
        var d = Analyze(Unscheduled("0/2 nodes are available: 2 node(s) didn't match pod anti-affinity rules."), nodes: [Node("n1"), Node("n2")], replicas: 3);

        Assert.Contains("it wants 3 replicas, and there are 2 nodes to put them on", Cause(d, "anti-affinity").Evidence);
    }

    [Fact]
    public void AnUnboundClaim_WhoseStorageClassIsntThere()
    {
        var claim = Obj("""{"metadata":{"name":"data"},"spec":{"storageClassName":"fast"},"status":{"phase":"Pending"}}""", "PersistentVolumeClaim");

        var d = Analyze(Unscheduled("0/1 nodes are available: pod has unbound immediate PersistentVolumeClaims."),
            claims: new Dictionary<string, KubeObject?> { ["data"] = claim }, classes: new Dictionary<string, KubeObject?> { ["fast"] = null });

        var cause = Cause(d, "unbound-volume");
        Assert.Contains("the claim data is Pending, StorageClass fast", cause.Evidence);
        Assert.Contains("there's no StorageClass fast", cause.Evidence);
    }

    [Fact]
    public void NoWordFromTheScheduler_SaysSo()
    {
        var pod = Obj("""{"metadata":{"name":"web-1","namespace":"shop"},"spec":{"schedulerName":"my-scheduler","containers":[{"name":"app"}]},"status":{"phase":"Pending"}}""", "Pod");

        Assert.Contains("my-scheduler", Cause(Analyze(pod), "not-tried").Fix);
    }

    // ---------- scheduled, not starting ----------

    private static KubeObject Scheduled(string statuses, string initStatuses = "[]") => Obj(
        "{\"metadata\":{\"name\":\"web-1\",\"namespace\":\"shop\"},\"spec\":{\"nodeName\":\"n1\",\"containers\":[{\"name\":\"app\"}]}," +
        "\"status\":{\"phase\":\"Pending\",\"containerStatuses\":" + statuses + ",\"initContainerStatuses\":" + initStatuses + "}}", "Pod");

    [Fact]
    public void AMissingConfigMapVolume_IsNamed()
    {
        var mount = new ClusterEvent("e", "Warning", "FailedMount", "MountVolume.SetUp failed for volume \"config\" : configmap \"app-config\" not found", 9, Now, "v1", "Pod", "web-1", "shop", "kubelet");

        var d = Analyze(Scheduled("""[{"name":"app","state":{"waiting":{"reason":"ContainerCreating"}}}]"""), events: [mount]);

        var cause = Cause(d, "mount");
        Assert.Equal("A volume it mounts is missing: configmap app-config", cause.Title);
        Assert.Contains("×9", cause.Evidence[0]);
        Assert.True(d.Scheduled);
    }

    [Fact]
    public void ConfigurationItCantFind_AndAnImageItCantPull()
    {
        var d = Analyze(Scheduled("""
            [{"name":"app","state":{"waiting":{"reason":"CreateContainerConfigError","message":"secret \"db\" not found"}}},
             {"name":"proxy","state":{"waiting":{"reason":"ImagePullBackOff","message":"Back-off pulling image \"envoy:nope\""}}}]
            """));

        Assert.Contains("secret \"db\" not found", Cause(d, "config-error").Evidence[0]);
        Assert.Equal("proxy's image can't be pulled", Cause(d, "image-pull").Title);
    }

    [Fact]
    public void AnInitContainer_StillRunning_OrCrashing()
    {
        var running = Analyze(Scheduled("[]", "[{\"name\":\"wait-for-db\",\"state\":{\"running\":{\"startedAt\":" + Q(Now.AddMinutes(-12).ToString("O")) + "}}}]"));
        Assert.Contains("12m", Cause(running, "init-running").Evidence[0]);

        var crashing = Cause(Analyze(Scheduled("[]", """[{"name":"migrate","state":{"waiting":{"reason":"CrashLoopBackOff"}}}]""")), "init-crashing");
        Assert.Equal("migrate", crashing.Container);
        Assert.Equal(DiagnosisAction.CrashDiagnosis, crashing.Actions);
    }

    [Fact]
    public void Requests_AreTheLargerOfTheAppsAndItsBiggestInitContainers()
    {
        var pod = Obj("""
            {"metadata":{"name":"p"},"spec":{
              "initContainers":[{"name":"i","resources":{"requests":{"memory":"1Gi"}}}],
              "containers":[{"name":"a","resources":{"requests":{"cpu":"200m","memory":"256Mi"}}},{"name":"b"}]}}
            """, "Pod");

        var requests = PendingDiagnoser.Requests(pod);

        Assert.Equal(0.2m, requests.Cpu);
        Assert.Equal(1024m * 1024 * 1024, requests.Memory);
    }

    [Fact]
    public async Task Diagnose_SaysWhatItCouldntRead()
    {
        var api = new FakeKubeApi
        {
            OnGet = path => path switch
            {
                _ when path.StartsWith("/api/v1/nodes", StringComparison.Ordinal) => throw new KubeApiException(HttpStatusCode.Forbidden, "forbidden"),
                _ when path.Contains("/events", StringComparison.Ordinal) => JsonDocument.Parse("""{"items":[]}""").RootElement.Clone(),
                _ => Unscheduled("0/2 nodes are available: 2 Insufficient memory.").Json
            }
        };

        var d = await PendingDiagnoser.DiagnoseAsync(api, new DiscoveryResult([], []), Unscheduled("x"), Now);

        Assert.Contains("no permission to read the nodes", d.Gaps);
        Assert.Contains(d.Gaps, g => g.Contains("isn't checked against them"));
        Assert.Contains(d.Causes, c => c.Id == "insufficient-memory");
    }
}
