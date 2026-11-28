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

    private static string? Column(string group, string kind, string title, string json, bool namespaced = true)
    {
        var type = new ResourceType { Group = group, Version = "v1", Kind = kind, Plural = kind.ToLowerInvariant() + "s", Namespaced = namespaced };
        return ResourceColumns.For(type).Single(c => c.Title == title).Value(Obj(json));
    }

    [Fact]
    public void Service_PortsAndExternalIp_LookLikeKubectl()
    {
        const string lb = """
            {"metadata":{"name":"s"},"spec":{"type":"LoadBalancer","ports":[{"port":80,"nodePort":30080,"protocol":"TCP"},{"port":53,"protocol":"UDP"}]},
             "status":{"loadBalancer":{"ingress":[{"ip":"1.2.3.4"}]}}}
            """;
        const string pending = """{"metadata":{"name":"s"},"spec":{"type":"LoadBalancer"}}""";
        const string clusterIp = """{"metadata":{"name":"s"},"spec":{"type":"ClusterIP"}}""";

        Assert.Equal("80:30080/TCP,53/UDP", Column("", "Service", "Ports", lb));
        Assert.Equal("1.2.3.4", Column("", "Service", "External IP", lb));
        Assert.Equal("<pending>", Column("", "Service", "External IP", pending));
        Assert.Equal("<none>", Column("", "Service", "External IP", clusterIp));
        Assert.Equal("<none>", Column("", "Service", "Ports", clusterIp));
    }

    [Fact]
    public void Endpoints_AreAbbreviatedAfterThree()
    {
        const string endpoints = """
            {"metadata":{"name":"e"},"subsets":[{"addresses":[{"ip":"10.0.0.1"},{"ip":"10.0.0.2"},{"ip":"10.0.0.3"},{"ip":"10.0.0.4"}],"ports":[{"port":8080}]}]}
            """;

        Assert.Equal("10.0.0.1:8080,10.0.0.2:8080,10.0.0.3:8080 + 1 more...", Column("", "Endpoints", "Endpoints", endpoints));
        Assert.Equal("<none>", Column("", "Endpoints", "Endpoints", """{"metadata":{"name":"e"}}"""));
    }

    [Fact]
    public void ConfigMap_DataCountsDataAndBinaryData()
    {
        Assert.Equal("3", Column("", "ConfigMap", "Data", """{"metadata":{"name":"c"},"data":{"a":"1","b":"2"},"binaryData":{"c":"AA=="}}"""));
        Assert.Equal("0", Column("", "ConfigMap", "Data", """{"metadata":{"name":"c"}}"""));
    }

    [Theory]
    [InlineData("""{"status":{"conditions":[{"type":"Complete","status":"True"}]}}""", "Complete")]
    [InlineData("""{"status":{"conditions":[{"type":"Failed","status":"True"}]}}""", "Failed")]
    [InlineData("""{"status":{"active":1}}""", "Running")]
    [InlineData("""{"status":{}}""", "Pending")]
    public void Job_Status(string status, string expected)
    {
        var job = Obj("""{"metadata":{"name":"j"},""" + status[1..]);

        Assert.Equal(expected, ResourceColumns.JobStatus(job));
    }

    [Fact]
    public void Bindings_SplitSubjectsByKind()
    {
        const string binding = """
            {"metadata":{"name":"b"},"roleRef":{"kind":"ClusterRole","name":"admin"},"subjects":[
              {"kind":"User","name":"alice"},{"kind":"Group","name":"devs"},{"kind":"ServiceAccount","name":"bot","namespace":"ci"},{"kind":"User","name":"bob"}]}
            """;

        Assert.Equal("ClusterRole/admin", Column("rbac.authorization.k8s.io", "ClusterRoleBinding", "Role", binding, namespaced: false));
        Assert.Equal("alice,bob", Column("rbac.authorization.k8s.io", "ClusterRoleBinding", "Users", binding, namespaced: false));
        Assert.Equal("devs", Column("rbac.authorization.k8s.io", "ClusterRoleBinding", "Groups", binding, namespaced: false));
        Assert.Equal("ci/bot", Column("rbac.authorization.k8s.io", "ClusterRoleBinding", "Service Accounts", binding, namespaced: false));
    }

    [Fact]
    public void Events_SortByLastSeenByDefault_AndShowTheObject()
    {
        var events = new ResourceType { Group = "", Version = "v1", Kind = "Event", Plural = "events", Namespaced = true };
        var columns = ResourceColumns.For(events);

        Assert.Equal("Last Seen", Assert.Single(columns, c => c.DefaultSort).Title);
        Assert.Equal("pod/web-1", Column("", "Event", "Object", """{"metadata":{"name":"x"},"involvedObject":{"kind":"Pod","name":"web-1"}}"""));
    }

    [Fact]
    public void EventTime_PrefersLastTimestampThenEventTime()
    {
        var withLast = Obj("""{"metadata":{"name":"e","creationTimestamp":"2025-01-01T00:00:00Z"},"lastTimestamp":"2025-01-03T00:00:00Z","eventTime":"2025-01-02T00:00:00Z"}""");
        var withEventTime = Obj("""{"metadata":{"name":"e","creationTimestamp":"2025-01-01T00:00:00Z"},"eventTime":"2025-01-02T00:00:00.000000Z"}""");

        Assert.Equal(new DateTimeOffset(2025, 1, 3, 0, 0, 0, TimeSpan.Zero), ResourceColumns.EventTime(withLast));
        Assert.Equal(new DateTimeOffset(2025, 1, 2, 0, 0, 0, TimeSpan.Zero), ResourceColumns.EventTime(withEventTime));
    }

    [Fact]
    public void PodMetrics_SumContainerUsage()
    {
        const string metrics = """
            {"metadata":{"name":"p"},"window":"30s","containers":[
              {"name":"a","usage":{"cpu":"250m","memory":"64Mi"}},{"name":"b","usage":{"cpu":"500000000n","memory":"32Mi"}}]}
            """;

        Assert.Equal("750m", Column("metrics.k8s.io", "PodMetrics", "CPU", metrics));
        Assert.Equal("96Mi", Column("metrics.k8s.io", "PodMetrics", "Memory", metrics));
    }

    [Fact]
    public void PersistentVolume_AbbreviatesAccessModesAndShowsClaim()
    {
        const string pv = """{"metadata":{"name":"pv"},"spec":{"accessModes":["ReadWriteOnce","ReadOnlyMany"],"claimRef":{"namespace":"db","name":"data"}}}""";

        Assert.Equal("RWO,ROX", Column("", "PersistentVolume", "Access Modes", pv, namespaced: false));
        Assert.Equal("db/data", Column("", "PersistentVolume", "Claim", pv, namespaced: false));
    }

    [Fact]
    public void StorageClass_MarksTheDefault()
    {
        const string sc = """{"metadata":{"name":"standard","annotations":{"storageclass.kubernetes.io/is-default-class":"true"}}}""";

        Assert.Equal("standard (default)", Column("storage.k8s.io", "StorageClass", "Name", sc, namespaced: false));
    }

    [Fact]
    public void Age_SortsByCreationTime_NotText()
    {
        var newer = Obj("""{"metadata":{"name":"a","creationTimestamp":"2025-01-09T00:00:00Z"}}""");
        var older = Obj("""{"metadata":{"name":"b","creationTimestamp":"2025-01-01T00:00:00Z"}}""");

        Assert.True(ResourceColumns.Age.SortValue(newer)!.CompareTo(ResourceColumns.Age.SortValue(older)) < 0);
    }
}
