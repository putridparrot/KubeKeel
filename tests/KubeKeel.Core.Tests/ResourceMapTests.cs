using KubeKeel.Resources;
using static KubeKeel.Core.Tests.FakeKubeApi;

namespace KubeKeel.Core.Tests;

public class ResourceMapTests
{
    private static readonly DateTimeOffset Now = new(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static string Owner(string kind, string uid) =>
        $$"""[{"apiVersion":"apps/v1","kind":"{{kind}}","name":"x","uid":"{{uid}}","controller":true}]""";

    private static KubeObject Deployment(string name, int replicas = 2, int ready = 2) => new(Json(
        "{\"metadata\":{\"name\":\"" + name + "\",\"namespace\":\"shop\",\"uid\":\"d-" + name + "\"}," +
        "\"spec\":{\"replicas\":" + replicas + ",\"selector\":{\"matchLabels\":{\"app\":\"" + name + "\"}}}," +
        "\"status\":{\"replicas\":" + replicas + ",\"readyReplicas\":" + ready + ",\"availableReplicas\":" + ready + "}}"), "Deployment", "apps/v1");

    private static KubeObject ReplicaSet(string name, string deployment, int replicas) => new(Json($$$"""
        {"metadata":{"name":"{{{name}}}","namespace":"shop","uid":"rs-{{{name}}}","ownerReferences":{{{Owner("Deployment", $"d-{deployment}")}}}},
         "spec":{"replicas":{{{replicas}}}},"status":{"replicas":{{{replicas}}},"readyReplicas":{{{replicas}}}}}
        """), "ReplicaSet", "apps/v1");

    private static KubeObject Pod(string name, string app, string? replicaSet, bool ready = true) => new(Json($$$"""
        {"metadata":{"name":"{{{name}}}","namespace":"shop","labels":{"app":"{{{app}}}"},"creationTimestamp":"2025-01-01T10:00:00Z"
                     {{{(replicaSet is null ? "" : $",\"ownerReferences\":{Owner("ReplicaSet", $"rs-{replicaSet}")}")}}}},
         "spec":{"containers":[{"name":"c"}]},
         "status":{"phase":"Running","containerStatuses":[{"name":"c","ready":{{{(ready ? "true" : "false")}}},"restartCount":0,
                   "state":{{{(ready ? """{"running":{}}""" : """{"waiting":{"reason":"CrashLoopBackOff"}}""")}}}}]}}
        """), "Pod", "v1");

    private static KubeObject Service(string name, string app) => new(Json(
        "{\"metadata\":{\"name\":\"" + name + "\",\"namespace\":\"shop\"},\"spec\":{\"selector\":{\"app\":\"" + app + "\"}}}"), "Service", "v1");

    private static KubeObject Ingress(string name, params string[] services) => new(Json($$$"""
        {"metadata":{"name":"{{{name}}}","namespace":"shop"},
         "spec":{"rules":[{"http":{"paths":[{{{string.Join(",", services.Select(s => $"{{\"path\":\"/\",\"backend\":{{\"service\":{{\"name\":\"{s}\"}}}}}}"))}}}]}}]}}
        """), "Ingress", "networking.k8s.io/v1");

    private static string Id(string kind, string name) => $"{kind}/shop/{name}";

    [Fact]
    public void AChain_RunsFromIngressToPods()
    {
        var graph = ResourceMap.Build(
            [Ingress("web", "web")], [Service("web", "web")], [Deployment("web")],
            [ReplicaSet("web-1", "web", 2), ReplicaSet("web-0", "web", 0)], // web-0: an old, empty one
            [Pod("web-1-a", "web", "web-1"), Pod("web-1-b", "web", "web-1")], Now);

        Assert.Contains(new MapEdge(Id("Ingress", "web"), Id("Service", "web")), graph.Edges);
        Assert.Contains(new MapEdge(Id("Service", "web"), Id("Deployment", "web")), graph.Edges); // to the workload, not its ReplicaSet
        Assert.Contains(new MapEdge(Id("Deployment", "web"), Id("ReplicaSet", "web-1")), graph.Edges);
        Assert.Contains(new MapEdge(Id("ReplicaSet", "web-1"), Id("Pod", "web-1-a")), graph.Edges);
        Assert.DoesNotContain(graph.Nodes, n => n.Item.Name == "web-0");
        Assert.All(graph.Nodes, n => Assert.Equal(HealthLevel.Ok, n.Level));
    }

    [Fact]
    public void WhereAChainBreaks_Shows()
    {
        var graph = ResourceMap.Build(
            [Ingress("web", "web", "missing")], [Service("web", "web"), Service("nothing", "nobody")], [Deployment("web", 1, 0)],
            [ReplicaSet("web-1", "web", 1)], [Pod("web-1-a", "web", "web-1", ready: false)], Now);

        var byName = graph.Nodes.ToDictionary(n => n.Id);
        Assert.Equal(HealthLevel.Problem, byName[Id("Ingress", "web")].Level);
        Assert.Contains("missing", byName[Id("Ingress", "web")].Reason);
        Assert.Equal(HealthLevel.Problem, byName[Id("Service", "web")].Level); // its only pod isn't ready
        Assert.Equal(HealthLevel.Warning, byName[Id("Service", "nothing")].Level);
        Assert.Equal(HealthLevel.Problem, byName[Id("Pod", "web-1-a")].Level);
    }

    [Fact]
    public void ManyPods_FoldIntoAMoreBox_KeepingTheWorstShown()
    {
        var pods = Enumerable.Range(1, 9).Select(i => Pod($"web-1-{i}", "web", "web-1", ready: i != 9)).ToList();

        var graph = ResourceMap.Build([], [], [Deployment("web", 9, 8)], [ReplicaSet("web-1", "web", 9)], pods, Now);

        var podBoxes = graph.Nodes.Where(n => n.Column == MapColumn.Pod).ToList();
        Assert.Equal(ResourceMap.MaxPods, podBoxes.Count);
        Assert.Contains(podBoxes, n => n.Item.Name == "web-1-9"); // the failing one is never folded away
        Assert.Equal(4, podBoxes.Single(n => n.More > 0).More);
    }

    [Fact]
    public void FinishedPods_AreLeftOut()
    {
        var done = new KubeObject(Json("""
            {"metadata":{"name":"report-123-abc","namespace":"shop"},"spec":{"containers":[{"name":"c"}]},"status":{"phase":"Succeeded"}}
            """), "Pod", "v1");

        var graph = ResourceMap.Build([], [], [], [], [done], Now);

        Assert.Empty(graph.Nodes);
    }

    [Fact]
    public void Around_IsOneAppsChain()
    {
        var graph = ResourceMap.Build([], [Service("web", "web"), Service("api", "api")], [Deployment("web"), Deployment("api")],
            [ReplicaSet("web-1", "web", 1), ReplicaSet("api-1", "api", 1)],
            [Pod("web-1-a", "web", "web-1"), Pod("api-1-a", "api", "api-1")], Now);

        var web = graph.Around(Id("Pod", "web-1-a"));

        Assert.Equal(["Deployment/shop/web", "Pod/shop/web-1-a", "ReplicaSet/shop/web-1", "Service/shop/web"], web.Nodes.Select(n => n.Id).Order());
    }

    [Fact]
    public void Layout_PutsEachChainInItsOwnBand_LeftToRight()
    {
        var graph = ResourceMap.Build([], [Service("web", "web"), Service("api", "api")], [Deployment("web"), Deployment("api")],
            [ReplicaSet("web-1", "web", 2), ReplicaSet("api-1", "api", 1)],
            [Pod("web-1-a", "web", "web-1"), Pod("web-1-b", "web", "web-1"), Pod("api-1-a", "api", "api-1")], Now);

        var places = MapLayout.Arrange(graph).ToDictionary(p => p.Node.Id);

        // columns in flow order, the empty Ingress column dropped
        Assert.Equal(0, places[Id("Service", "web")].Column);
        Assert.Equal(3, places[Id("Pod", "web-1-a")].Column);

        // web (the bigger chain) on top, its pods in rows 0 and 1; api's chain below, from row 2
        Assert.Equal(0, places[Id("Service", "web")].Row);
        Assert.Equal([0, 1], new[] { places[Id("Pod", "web-1-a")].Row, places[Id("Pod", "web-1-b")].Row }.Order());
        Assert.Equal(2, places[Id("Service", "api")].Row);
        Assert.Equal(2, places[Id("Pod", "api-1-a")].Row);

        // no two boxes in one spot
        Assert.Equal(places.Count, places.Values.Select(p => (p.Column, p.Row)).Distinct().Count());
    }
}
