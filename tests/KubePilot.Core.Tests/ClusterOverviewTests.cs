using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class ClusterOverviewTests
{
    private static readonly DateTimeOffset Now = new(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static KubeObject Pod(string name, string phase, string containerStatus = """{"ready":true,"restartCount":0,"state":{"running":{}}}""",
        string created = "2025-01-01T11:00:00Z", string? node = "n1", string resources = "{}") =>
        new(Json($$$"""
            {"metadata":{"name":"{{{name}}}","namespace":"shop","creationTimestamp":"{{{created}}}"},
             "spec":{{{(node is null ? "{" : $"{{\"nodeName\":\"{node}\",")}}}"containers":[{"name":"c","resources":{{{resources}}}}]},
             "status":{"phase":"{{{phase}}}","containerStatuses":[{"name":"c",{{{containerStatus.TrimStart('{')}}}]}}
            """), "Pod", "v1");

    [Fact]
    public void Classify_UsesKubectlStatus()
    {
        Assert.Equal(PodHealth.Running, ClusterOverview.Classify(Pod("a", "Running"), out _));
        Assert.Equal(PodHealth.NotReady, ClusterOverview.Classify(Pod("b", "Running", """{"ready":false,"restartCount":0,"state":{"running":{}}}"""), out _));
        Assert.Equal(PodHealth.Failing, ClusterOverview.Classify(
            Pod("c", "Running", """{"ready":false,"restartCount":7,"state":{"waiting":{"reason":"CrashLoopBackOff"}}}"""), out var status));
        Assert.Equal("CrashLoopBackOff", status);
        Assert.Equal(PodHealth.Succeeded, ClusterOverview.Classify(Pod("d", "Succeeded", """{"ready":false,"restartCount":0,"state":{"terminated":{"reason":"Completed","exitCode":0}}}"""), out _));
    }

    [Fact]
    public void Pods_ListsProblems_WorstFirst()
    {
        var pods = new[]
        {
            Pod("fine", "Running"),
            Pod("flaky", "Running", """{"ready":true,"restartCount":9,"state":{"running":{}},"lastState":{"terminated":{"reason":"Error","finishedAt":"2025-01-01T11:50:00Z"}}}"""),
            Pod("old-restarts", "Running", """{"ready":true,"restartCount":167,"state":{"running":{}},"lastState":{"terminated":{"reason":"Unknown","finishedAt":"2024-12-20T09:00:00Z"}}}"""), // e.g. Docker Desktop restarts: history, not a problem
            Pod("crash", "Running", """{"ready":false,"restartCount":3,"state":{"waiting":{"reason":"CrashLoopBackOff"}}}"""),
            Pod("starting", "Pending", """{"ready":false,"restartCount":0,"state":{"waiting":{"reason":"ContainerCreating"}}}""", created: "2025-01-01T11:59:00Z"),
            Pod("stuck", "Pending", """{"ready":false,"restartCount":0,"state":{"waiting":{"reason":"ContainerCreating"}}}""", created: "2025-01-01T11:30:00Z"),
        };

        var summary = ClusterOverview.Pods(pods, Now);

        Assert.Equal(6, summary.Total);
        Assert.Equal((3, 1, 2), (summary.Count(PodHealth.Running), summary.Count(PodHealth.Failing), summary.Count(PodHealth.Pending)));
        Assert.Equal(["crash", "stuck", "flaky"], summary.Problems.Select(p => p.Pod.Name)); // "starting" is only a minute old
        Assert.Equal("pending for 30m", summary.Problems[1].Why);
        Assert.Equal("9 restarts, the last 10m ago", summary.Problems[2].Why);
    }

    [Fact]
    public void Workloads_NotFullyReady_AreProblems()
    {
        var deployment = new KubeObject(Json("""{"metadata":{"name":"web","namespace":"shop"},"spec":{"replicas":3},"status":{"readyReplicas":1}}"""), "Deployment", "apps/v1");
        var healthy = new KubeObject(Json("""{"metadata":{"name":"api","namespace":"shop"},"spec":{"replicas":2},"status":{"readyReplicas":2}}"""), "Deployment", "apps/v1");
        var daemonSet = new KubeObject(Json("""{"metadata":{"name":"agent","namespace":"kube-system"},"status":{"desiredNumberScheduled":3,"numberReady":2}}"""), "DaemonSet", "apps/v1");
        var scaledToZero = new KubeObject(Json("""{"metadata":{"name":"off","namespace":"shop"},"spec":{"replicas":0},"status":{}}"""), "Deployment", "apps/v1");

        var problems = ClusterOverview.Workloads([deployment, healthy, daemonSet, scaledToZero]);

        Assert.Equal([("agent", 3, 2), ("web", 3, 1)], problems.Select(p => (p.Item.Name, p.Desired, p.Ready)));
    }

    [Fact]
    public void Nodes_CountReadyNotReadyAndCordoned()
    {
        KubeObject Node(string name, string ready, bool cordoned = false) => new(Json($$$"""
            {"metadata":{"name":"{{{name}}}"},"spec":{"unschedulable":{{{(cordoned ? "true" : "false")}}}},
             "status":{"conditions":[{"type":"Ready","status":"{{{ready}}}"}]}}
            """), "Node", "v1");

        var summary = ClusterOverview.Nodes([Node("a", "True"), Node("b", "True", cordoned: true), Node("c", "False")]);

        Assert.Equal((3, 2, 1, 1), (summary.Total, summary.Ready, summary.NotReady, summary.Cordoned));
        Assert.Equal("c", summary.Problems.Single().Name);
    }

    [Fact]
    public void Services_WithoutReadyPods_AreProblems()
    {
        // placeholders rather than interpolation: the JSON ends in runs of braces
        KubeObject Service(string name, string app, string type = "ClusterIP") => new(Json("""
            {"metadata":{"name":"NAME","namespace":"shop"},"spec":{"type":"TYPE","selector":{"app":"APP"}}}
            """.Replace("NAME", name).Replace("TYPE", type).Replace("APP", app)), "Service", "v1");
        KubeObject LabelledPod(string name, string app, bool ready) => new(Json("""
            {"metadata":{"name":"NAME","namespace":"shop","labels":{"app":"APP"}},"spec":{"containers":[{"name":"c"}]},
             "status":{"phase":"Running","containerStatuses":[{"name":"c","ready":READY,"restartCount":0,"state":{"running":{}}}]}}
            """.Replace("NAME", name).Replace("APP", app).Replace("READY", ready ? "true" : "false")), "Pod", "v1");

        var pods = new[] { LabelledPod("web-1", "web", ready: true), LabelledPod("api-1", "api", ready: false) };
        var services = new[] { Service("web", "web"), Service("api", "api"), Service("ghost", "nothing"), Service("ext", "x", "ExternalName") };

        var problems = ClusterOverview.Services(services, pods);

        Assert.Equal([("api", "its 1 pod isn't ready"), ("ghost", "nothing in its namespace creates pods with its selector's labels")],
            problems.Select(p => (p.Service.Name, p.Diagnosis.Summary)));
    }

    [Fact]
    public void NodePressure_ListsConditionsThatAreTrue()
    {
        var node = new KubeObject(Json("""
            {"metadata":{"name":"n1"},"status":{"conditions":[
              {"type":"Ready","status":"True"},{"type":"MemoryPressure","status":"True"},{"type":"DiskPressure","status":"False"}]}}
            """), "Node", "v1");

        Assert.Equal([("n1", "MemoryPressure")], ClusterOverview.NodePressure([node]).Select(p => (p.Node.Name, p.Condition)));
    }

    [Fact]
    public void Capacity_SumsRequestsOfScheduledUnfinishedPods()
    {
        var node = new KubeObject(Json("""{"metadata":{"name":"n1"},"status":{"allocatable":{"cpu":"4","memory":"8Gi"}}}"""), "Node", "v1");
        var pods = new[]
        {
            Pod("a", "Running", resources: """{"requests":{"cpu":"500m","memory":"1Gi"},"limits":{"cpu":"1"}}"""),
            Pod("b", "Running", resources: """{"requests":{"cpu":"250m"}}"""),
            Pod("done", "Succeeded", resources: """{"requests":{"cpu":"2"}}"""),              // finished: holds nothing
            Pod("unscheduled", "Pending", node: null, resources: """{"requests":{"cpu":"2"}}""") // not on a node yet
        };
        var metrics = new KubeObject(Json("""{"metadata":{"name":"n1"},"usage":{"cpu":"1","memory":"2Gi"}}"""), "NodeMetrics", "metrics.k8s.io/v1beta1");

        var capacity = ClusterOverview.Capacity([node], pods, [metrics]);

        Assert.Equal((4m, 8m * 1024 * 1024 * 1024), (capacity.Allocatable.Cpu, capacity.Allocatable.Memory));
        Assert.Equal((0.75m, 1m * 1024 * 1024 * 1024), (capacity.Requests.Cpu, capacity.Requests.Memory));
        Assert.Equal(1m, capacity.Limits.Cpu);
        Assert.Equal(1m, capacity.Used!.Value.Cpu);
        Assert.Null(ClusterOverview.Capacity([node], pods, null).Used);
    }

    [Fact]
    public void Capacity_ForANamespace_UsesItsPodsAndPodMetrics()
    {
        var node = new KubeObject(Json("""{"metadata":{"name":"n1"},"status":{"allocatable":{"cpu":"4","memory":"8Gi"}}}"""), "Node", "v1");
        var pods = new[] { Pod("a", "Running", resources: """{"requests":{"cpu":"500m","memory":"1Gi"}}""") };
        var podMetrics = new[]
        {
            new KubeObject(Json("""{"metadata":{"name":"a","namespace":"ns"},"containers":[{"name":"c1","usage":{"cpu":"100m","memory":"64Mi"}},{"name":"c2","usage":{"cpu":"50m","memory":"64Mi"}}]}"""), "PodMetrics", "metrics.k8s.io/v1beta1")
        };

        var capacity = ClusterOverview.Capacity([node], pods, podMetrics);

        Assert.Equal(4m, capacity.Allocatable.Cpu);  // still the whole cluster's nodes
        Assert.Equal(0.5m, capacity.Requests.Cpu);   // only the namespace's pods
        Assert.Equal((0.15m, 128m * 1024 * 1024), (capacity.Used!.Value.Cpu, capacity.Used.Value.Memory));
    }
}
