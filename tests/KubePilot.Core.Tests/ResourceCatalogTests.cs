using KubePilot.Resources;

namespace KubePilot.Core.Tests;

public class ResourceCatalogTests
{
    private static ResourceType T(string group, string kind, string plural, params string[] verbs) => new()
    {
        Group = group, Version = "v1", Kind = kind, Plural = plural,
        Verbs = verbs.Length == 0 ? ["list", "watch"] : verbs
    };

    [Fact]
    public void Categorize_PutsBuiltInsIntoSectionsInAFixedOrder()
    {
        var categories = ResourceCatalog.Categorize(
        [
            T("apps", "Deployment", "deployments"),
            T("", "Service", "services"),
            T("", "Pod", "pods"),
            T("", "ConfigMap", "configmaps"),
            T("", "Node", "nodes")
        ]);

        Assert.Equal(["Workloads", "Network", "Config", "Cluster"], categories.Select(c => c.Name));
        Assert.Equal(["Pod", "Deployment"], categories[0].Types.Select(t => t.Kind)); // Pods before Deployments
    }

    [Fact]
    public void Categorize_GroupsCustomResourcesByApiGroup()
    {
        var categories = ResourceCatalog.Categorize(
        [
            T("example.com", "Widget", "widgets"),
            T("cert-manager.io", "Issuer", "issuers"),
            T("cert-manager.io", "Certificate", "certificates")
        ]);

        Assert.Equal(["Custom: cert-manager.io", "Custom: example.com"], categories.Select(c => c.Name));
        Assert.Equal(["Certificates", "Issuers"], categories[0].Types.Select(t => t.Title));
    }

    [Fact]
    public void Categorize_UnknownBuiltInKinds_GoToOther()
    {
        var categories = ResourceCatalog.Categorize([T("newthing.k8s.io", "Gizmo", "gizmos")]);

        Assert.Equal("Other", Assert.Single(categories).Name);
    }

    [Fact]
    public void Categorize_SkipsUnlistableAndDuplicateTypes()
    {
        var categories = ResourceCatalog.Categorize(
        [
            T("", "Binding", "bindings", "create"),
            T("authorization.k8s.io", "SelfSubjectAccessReview", "selfsubjectaccessreviews", "create"),
            T("events.k8s.io", "Event", "events"),
            T("", "Event", "events")
        ]);

        var only = Assert.Single(Assert.Single(categories).Types);
        Assert.Equal("", only.Group);
    }

    [Theory]
    [InlineData("pod", true)]
    [InlineData("PODS", true)]
    [InlineData("po", true)]       // short name
    [InlineData("p", true)]        // substring of title
    [InlineData("deploy", false)]
    [InlineData("", true)]
    public void MatchesSearch_ChecksTitlePluralKindAndShortNames(string search, bool expected)
    {
        var pods = T("", "Pod", "pods") with { ShortNames = ["po"] };

        Assert.Equal(expected, ResourceCatalog.MatchesSearch(pods, search));
    }
}
