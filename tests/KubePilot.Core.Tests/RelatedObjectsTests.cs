using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class RelatedObjectsTests
{
    private static KubeObject Obj(string json, string kind, string apiVersion = "v1") => new(Json(json), kind, apiVersion);

    private static readonly KubeObject[] Pods =
    [
        Obj("""
            {"metadata":{"name":"web-1","namespace":"shop","labels":{"app":"web"}},
             "spec":{"nodeName":"n1","serviceAccountName":"web-sa",
               "volumes":[{"name":"data","persistentVolumeClaim":{"claimName":"web-data"}},{"name":"cfg","configMap":{"name":"web-config"}}],
               "containers":[{"name":"c","env":[{"name":"PASSWORD","valueFrom":{"secretKeyRef":{"name":"db","key":"password"}}}]}]}}
            """, "Pod"),
        Obj("""
            {"metadata":{"name":"api-1","namespace":"shop","labels":{"app":"api"}},
             "spec":{"nodeName":"n2","imagePullSecrets":[{"name":"registry"}],
               "volumes":[{"name":"all","projected":{"sources":[{"configMap":{"name":"shared"}}]}}],
               "containers":[{"name":"c","envFrom":[{"configMapRef":{"name":"api-env"}}]}]}}
            """, "Pod"),
        Obj("""{"metadata":{"name":"web-x","namespace":"other","labels":{"app":"web"}},"spec":{"nodeName":"n1","containers":[{"name":"c"}]}}""", "Pod")
    ];

    private static string[] Names(KubeObject item) => RelatedObjects.Pods(item, Pods).Select(p => p.Name).ToArray();

    [Fact]
    public void Deployment_ItsSelectorsPods_InItsNamespace()
    {
        var deployment = Obj("""{"metadata":{"name":"web","namespace":"shop"},"spec":{"selector":{"matchLabels":{"app":"web"}}}}""", "Deployment", "apps/v1");

        Assert.Equal(["web-1"], Names(deployment)); // web-x has the label but is in another namespace
    }

    [Fact]
    public void Node_ItsPods_InEveryNamespace()
    {
        Assert.Equal(["web-x", "web-1"], Names(Obj("""{"metadata":{"name":"n1"}}""", "Node")));
    }

    [Theory]
    [InlineData("PersistentVolumeClaim", "web-data", "web-1")]
    [InlineData("ConfigMap", "web-config", "web-1")]
    [InlineData("ConfigMap", "shared", "api-1")]   // projected volume
    [InlineData("ConfigMap", "api-env", "api-1")]  // envFrom
    [InlineData("Secret", "db", "web-1")]          // env valueFrom
    [InlineData("Secret", "registry", "api-1")]    // image pull secret
    [InlineData("ServiceAccount", "web-sa", "web-1")]
    public void ReferencedObjects_ArePairedWithTheirPods(string kind, string name, string pod)
    {
        Assert.Equal([pod], Names(Obj($$$"""{"metadata":{"name":"{{{name}}}","namespace":"shop"}}""", kind)));
    }

    [Fact]
    public void HasPods_NotForPodsOrUnrelatedKinds()
    {
        Assert.False(RelatedObjects.HasPods(Pods[0]));
        Assert.False(RelatedObjects.HasPods(Obj("""{"metadata":{"name":"r"}}""", "ClusterRole", "rbac.authorization.k8s.io/v1")));
        Assert.True(RelatedObjects.HasPods(Obj("""{"metadata":{"name":"s"},"spec":{"selector":{"app":"web"}}}""", "Service")));
    }
}
