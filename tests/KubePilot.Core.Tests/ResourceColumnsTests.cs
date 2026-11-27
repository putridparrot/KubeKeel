using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class ResourceColumnsTests
{
    private static KubeObject Obj(string json) => new(Json(json));

    private static KubeObject PodWith(string status, string extraMetadata = "") => Obj($$"""
        {"metadata":{"name":"p","namespace":"default"{{extraMetadata}}},
         "spec":{"containers":[{"name":"a"},{"name":"b"}]},
         "status":{{status}}}
        """);

    [Fact]
    public void PodStatus_UsesPhaseWhenContainersAreRunning()
    {
        var pod = PodWith("""{"phase":"Running","containerStatuses":[{"ready":true,"state":{"running":{}}}]}""");

        Assert.Equal("Running", ResourceColumns.PodStatus(pod));
    }

    [Fact]
    public void PodStatus_ShowsWaitingReason()
    {
        var pod = PodWith("""{"phase":"Running","containerStatuses":[{"state":{"waiting":{"reason":"CrashLoopBackOff"}}}]}""");

        Assert.Equal("CrashLoopBackOff", ResourceColumns.PodStatus(pod));
    }

    [Fact]
    public void PodStatus_ShowsTerminatedReason()
    {
        var pod = PodWith("""{"phase":"Running","containerStatuses":[{"state":{"terminated":{"reason":"OOMKilled","exitCode":137}}}]}""");

        Assert.Equal("OOMKilled", ResourceColumns.PodStatus(pod));
    }

    [Fact]
    public void PodStatus_TerminatedWithoutReason_ShowsExitCode()
    {
        var pod = PodWith("""{"phase":"Running","containerStatuses":[{"state":{"terminated":{"exitCode":2}}}]}""");

        Assert.Equal("ExitCode:2", ResourceColumns.PodStatus(pod));
    }

    [Fact]
    public void PodStatus_ShowsFailingInitContainer_ButNotACompletedOne()
    {
        var failing = PodWith("""{"phase":"Pending","initContainerStatuses":[{"state":{"waiting":{"reason":"ImagePullBackOff"}}}]}""");
        var completed = PodWith("""{"phase":"Running","initContainerStatuses":[{"state":{"terminated":{"reason":"Completed","exitCode":0}}}]}""");

        Assert.Equal("Init:ImagePullBackOff", ResourceColumns.PodStatus(failing));
        Assert.Equal("Running", ResourceColumns.PodStatus(completed));
    }

    [Fact]
    public void PodStatus_Terminating_WinsOverEverything()
    {
        var pod = PodWith("""{"phase":"Running"}""", ""","deletionTimestamp":"2025-01-01T00:00:00Z" """);

        Assert.Equal("Terminating", ResourceColumns.PodStatus(pod));
    }

    [Fact]
    public void PodStatus_UsesStatusReasonWhenSet()
    {
        var pod = PodWith("""{"phase":"Failed","reason":"Evicted"}""");

        Assert.Equal("Evicted", ResourceColumns.PodStatus(pod));
    }

    [Fact]
    public void PodReady_CountsReadyOfAllContainers()
    {
        var pod = PodWith("""{"containerStatuses":[{"ready":true},{"ready":false}]}""");
        var notStarted = PodWith("""{"phase":"Pending"}""");

        Assert.Equal("1/2", ResourceColumns.PodReady(pod));
        Assert.Equal("0/2", ResourceColumns.PodReady(notStarted));
    }

    [Fact]
    public void PodRestarts_SumsContainerRestarts()
    {
        var pod = PodWith("""{"containerStatuses":[{"restartCount":2},{"restartCount":3}]}""");
        var none = PodWith("""{"containerStatuses":[{"restartCount":0}]}""");

        Assert.Equal(5, ResourceColumns.PodRestartCount(pod));
        Assert.Equal("5", ResourceColumns.PodRestarts(pod));
        Assert.Equal("0", ResourceColumns.PodRestarts(none));
    }

    [Fact]
    public void PodRestarts_IncludesTimeSinceLastRestart()
    {
        var finished = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O");
        var pod = PodWith("""{"containerStatuses":[{"restartCount":1,"lastState":{"terminated":{"finishedAt":"FINISHED"}}}]}""".Replace("FINISHED", finished));

        Assert.Equal("1 (5m ago)", ResourceColumns.PodRestarts(pod));
    }

    [Fact]
    public void NodeStatus_ReflectsReadyConditionAndCordon()
    {
        var ready = Obj("""{"metadata":{"name":"n"},"status":{"conditions":[{"type":"Ready","status":"True"}]}}""");
        var notReady = Obj("""{"metadata":{"name":"n"},"status":{"conditions":[{"type":"Ready","status":"False"}]}}""");
        var cordoned = Obj("""{"metadata":{"name":"n"},"spec":{"unschedulable":true},"status":{"conditions":[{"type":"Ready","status":"True"}]}}""");
        var unknown = Obj("""{"metadata":{"name":"n"}}""");

        Assert.Equal("Ready", ResourceColumns.NodeStatus(ready));
        Assert.Equal("NotReady", ResourceColumns.NodeStatus(notReady));
        Assert.Equal("Ready,SchedulingDisabled", ResourceColumns.NodeStatus(cordoned));
        Assert.Equal("Unknown", ResourceColumns.NodeStatus(unknown));
    }

    [Fact]
    public void NodeRoles_ComeFromRoleLabels()
    {
        var node = Obj("""
            {"metadata":{"name":"n","labels":{
              "node-role.kubernetes.io/worker":"","node-role.kubernetes.io/control-plane":"","kubernetes.io/role":"agent","other":"x"}}}
            """);
        var none = Obj("""{"metadata":{"name":"n","labels":{"other":"x"}}}""");

        Assert.Equal("agent,control-plane,worker", ResourceColumns.NodeRoles(node));
        Assert.Equal("<none>", ResourceColumns.NodeRoles(none));
    }

    [Fact]
    public void For_KnownKinds_GetSpecificColumns_NamespacedTypesGetNamespaceFirst()
    {
        var pods = new ResourceType { Group = "", Version = "v1", Kind = "Pod", Plural = "pods", Namespaced = true };
        var nodes = new ResourceType { Group = "", Version = "v1", Kind = "Node", Plural = "nodes", Namespaced = false };
        var deployments = new ResourceType { Group = "apps", Version = "v1", Kind = "Deployment", Plural = "deployments", Namespaced = true };

        Assert.Equal(["Namespace", "Name", "Ready", "Status", "Restarts", "Node", "IP", "Age"], ResourceColumns.For(pods).Select(c => c.Title));
        Assert.Equal(["Name", "Status", "Roles", "Version", "Internal IP", "Age"], ResourceColumns.For(nodes).Select(c => c.Title));
        Assert.Equal(["Namespace", "Name", "Ready", "Up-to-date", "Available", "Age"], ResourceColumns.For(deployments).Select(c => c.Title));
    }

    [Fact]
    public void For_UnknownKinds_GetDefaultColumns()
    {
        var widgets = new ResourceType { Group = "example.com", Version = "v1", Kind = "Widget", Plural = "widgets", Namespaced = true };
        var clusterWidgets = widgets with { Namespaced = false };

        Assert.Equal(["Namespace", "Name", "Age"], ResourceColumns.For(widgets).Select(c => c.Title));
        Assert.Equal(["Name", "Age"], ResourceColumns.For(clusterWidgets).Select(c => c.Title));
    }

    [Fact]
    public void Deployment_ReadyShowsReadyOverDesired()
    {
        var deployments = new ResourceType { Group = "apps", Version = "v1", Kind = "Deployment", Plural = "deployments", Namespaced = true };
        var ready = ResourceColumns.For(deployments).Single(c => c.Title == "Ready");

        Assert.Equal("2/3", ready.Value(Obj("""{"metadata":{"name":"d"},"spec":{"replicas":3},"status":{"readyReplicas":2}}""")));
        Assert.Equal("0/1", ready.Value(Obj("""{"metadata":{"name":"d"},"spec":{},"status":{}}""")));
    }

    [Fact]
    public void Age_SortsByCreationTime_NotText()
    {
        var newer = Obj("""{"metadata":{"name":"a","creationTimestamp":"2025-01-09T00:00:00Z"}}""");
        var older = Obj("""{"metadata":{"name":"b","creationTimestamp":"2025-01-01T00:00:00Z"}}""");

        Assert.True(ResourceColumns.Age.SortValue(newer)!.CompareTo(ResourceColumns.Age.SortValue(older)) < 0);
    }
}
