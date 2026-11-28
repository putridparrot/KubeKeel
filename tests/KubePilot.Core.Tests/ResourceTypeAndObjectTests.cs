using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class ResourceTypeAndObjectTests
{
    private static ResourceType Type(string group, string kind, string plural, bool namespaced = true) =>
        new() { Group = group, Version = "v1", Kind = kind, Plural = plural, Namespaced = namespaced };

    [Fact]
    public void ListPath_BuildsCoreAndGroupUrls()
    {
        var pods = Type("", "Pod", "pods");
        var deployments = Type("apps", "Deployment", "deployments");
        var nodes = Type("", "Node", "nodes", namespaced: false);

        Assert.Equal("/api/v1/pods", pods.ListPath());
        Assert.Equal("/api/v1/namespaces/apps/pods", pods.ListPath("apps"));
        Assert.Equal("/apis/apps/v1/deployments", deployments.ListPath(""));
        Assert.Equal("/apis/apps/v1/namespaces/team-a/deployments", deployments.ListPath("team-a"));
        Assert.Equal("/api/v1/nodes", nodes.ListPath("ignored"));
    }

    [Fact]
    public void RouteAndKubectlNames()
    {
        Assert.Equal("/r/core/v1/pods", Type("", "Pod", "pods").RoutePath);
        Assert.Equal("/r/apps/v1/deployments", Type("apps", "Deployment", "deployments").RoutePath);
        Assert.Equal("pods", Type("", "Pod", "pods").KubectlName);
        Assert.Equal("deployments.apps", Type("apps", "Deployment", "deployments").KubectlName);
    }

    [Theory]
    [InlineData("Pod", "Pods")]
    [InlineData("Endpoints", "Endpoints")]
    [InlineData("ComponentStatus", "Component Statuses")]
    [InlineData("Ingress", "Ingresses")]
    [InlineData("IngressClass", "Ingress Classes")]
    [InlineData("NetworkPolicy", "Network Policies")]
    [InlineData("Gateway", "Gateways")]
    [InlineData("CSIDriver", "CSI Drivers")]
    [InlineData("APIService", "API Services")]
    [InlineData("CustomResourceDefinition", "Custom Resource Definitions")]
    public void Title_HumanisesAndPluralisesTheKind(string kind, string expected)
    {
        Assert.Equal(expected, Type("", kind, "x").Title);
    }

    [Fact]
    public void KubeObject_ReadsMetadata()
    {
        var item = new KubeObject(Json("""
            {"metadata":{"name":"web","namespace":"shop","uid":"u-1","resourceVersion":"42",
             "creationTimestamp":"2025-01-02T03:04:05Z","labels":{"app":"web"}}}
            """), kind: "Pod", apiVersion: "v1");

        Assert.Equal("web", item.Name);
        Assert.Equal("shop", item.Namespace);
        Assert.Equal("shop/web", item.Key);
        Assert.Equal("u-1", item.Uid);
        Assert.Equal("42", item.ResourceVersion);
        Assert.Equal(new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero), item.CreationTimestamp);
        Assert.Equal("web", item.Labels["app"]);
        Assert.Equal("Pod", item.Kind);
    }

    [Fact]
    public void KubeObject_ClusterScopedKeyIsJustTheName()
    {
        Assert.Equal("node-1", new KubeObject(Json("""{"metadata":{"name":"node-1"}}""")).Key);
    }

    [Fact]
    public void KubeObject_GetHandlesMissingPathsAndValueKinds()
    {
        var item = new KubeObject(Json("""{"metadata":{"name":"x"},"spec":{"replicas":3,"paused":true,"name":"n"}}"""));

        Assert.Equal(3, item.GetInt64("spec", "replicas"));
        Assert.Equal("true", item.GetString("spec", "paused"));
        Assert.Equal("n", item.GetString("spec", "name"));
        Assert.Null(item.GetString("spec", "missing", "deeper"));
        Assert.Null(item.GetString("spec", "replicas", "not-an-object"));
        Assert.Empty(item.GetArray("spec", "containers"));
    }

    [Fact]
    public void KubeObject_ToYaml_PutsApiVersionAndKindFirst()
    {
        var item = new KubeObject(Json("""{"metadata":{"name":"web"},"spec":{"replicas":2}}"""), "Deployment", "apps/v1");

        var lines = item.ToYaml().Split('\n');

        Assert.Equal("apiVersion: apps/v1", lines[0].TrimEnd('\r'));
        Assert.Equal("kind: Deployment", lines[1].TrimEnd('\r'));
        Assert.Contains(lines, l => l.TrimEnd('\r') == "  replicas: 2");
    }

    [Fact]
    public void KubeObject_ToYaml_HidesManagedFieldsUnlessAsked()
    {
        var item = new KubeObject(Json("""{"metadata":{"name":"web","managedFields":[{"manager":"kubectl"}]}}"""), "Pod", "v1");

        Assert.DoesNotContain("managedFields", item.ToYaml());
        Assert.Contains("managedFields", item.ToYaml(includeManagedFields: true));
    }

    [Fact]
    public void Discovery_FindKind_ResolvesApiVersionAndKind()
    {
        var replicaSets = Type("apps", "ReplicaSet", "replicasets");
        var hpaV2 = new ResourceType { Group = "autoscaling", Version = "v2", Kind = "HorizontalPodAutoscaler", Plural = "horizontalpodautoscalers" };
        var nodes = Type("", "Node", "nodes", namespaced: false);
        var result = new DiscoveryResult([replicaSets, hpaV2, nodes], []);

        Assert.Same(replicaSets, result.FindKind("apps/v1", "ReplicaSet"));
        Assert.Same(nodes, result.FindKind("v1", "Node"));
        Assert.Same(hpaV2, result.FindKind("autoscaling/v1", "HorizontalPodAutoscaler")); // falls back to the served version
        Assert.Null(result.FindKind("apps/v1", "Deployment"));
        Assert.Null(result.FindKind(null, "Node"));
    }

    [Fact]
    public void KubeObject_As_DeserialisesTypedModel()
    {
        var item = new KubeObject(Json("""{"apiVersion":"v1","kind":"Pod","metadata":{"name":"web"},"spec":{"nodeName":"n1"}}"""));

        var pod = item.As<k8s.Models.V1Pod>();

        Assert.Equal("web", pod.Metadata.Name);
        Assert.Equal("n1", pod.Spec.NodeName);
        Assert.Same(pod, item.As<k8s.Models.V1Pod>());
    }
}
