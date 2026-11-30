using KubeKeel.Resources;
using static KubeKeel.Core.Tests.FakeKubeApi;

namespace KubeKeel.Core.Tests;

public class RbacTests
{
    private static KubeObject Role(string kind, string name, string? ns, string rules) =>
        new(Json("{\"metadata\":{\"name\":\"" + name + "\"" + (ns is null ? "" : ",\"namespace\":\"" + ns + "\"") + "},\"rules\":" + rules + "}"),
            kind, "rbac.authorization.k8s.io/v1");

    private static KubeObject Binding(string kind, string name, string? ns, string roleKind, string roleName, string subjects) =>
        new(Json("{\"metadata\":{\"name\":\"" + name + "\"" + (ns is null ? "" : ",\"namespace\":\"" + ns + "\"") + "}," +
                 "\"roleRef\":{\"kind\":\"" + roleKind + "\",\"name\":\"" + roleName + "\"},\"subjects\":" + subjects + "}"),
            kind, "rbac.authorization.k8s.io/v1");

    private static readonly RbacSubject Web = new("ServiceAccount", "web", "shop");

    private static RbacModel Model() => RbacModel.Build(
        roles:
        [
            Role("Role", "pod-reader", "shop", """[{"apiGroups":[""],"resources":["pods","pods/log"],"verbs":["get","list","watch"]}]"""),
            Role("Role", "one-secret", "shop", """[{"apiGroups":[""],"resources":["secrets"],"resourceNames":["web-tls"],"verbs":["get"]}]"""),
        ],
        clusterRoles:
        [
            Role("ClusterRole", "deployer", null, """[{"apiGroups":["apps"],"resources":["deployments","deployments/scale"],"verbs":["*"]}]"""),
            Role("ClusterRole", "node-viewer", null, """[{"apiGroups":[""],"resources":["nodes"],"verbs":["get","list"]}]"""),
        ],
        roleBindings:
        [
            Binding("RoleBinding", "web-reads-pods", "shop", "Role", "pod-reader", """[{"kind":"ServiceAccount","name":"web"}]"""),
            Binding("RoleBinding", "web-tls", "shop", "Role", "one-secret", """[{"kind":"ServiceAccount","name":"web","namespace":"shop"}]"""),
            Binding("RoleBinding", "ci-deploys", "shop", "ClusterRole", "deployer", """[{"kind":"User","name":"ci"}]"""),
            Binding("RoleBinding", "broken", "shop", "Role", "gone", """[{"kind":"User","name":"bob"}]"""),
        ],
        clusterRoleBindings:
        [
            Binding("ClusterRoleBinding", "everyone-sees-nodes", null, "ClusterRole", "node-viewer", """[{"kind":"Group","name":"system:authenticated"}]"""),
        ]);

    [Fact]
    public void AServiceAccount_CanDoWhatItsRoleAllows_InThatNamespaceOnly()
    {
        var model = Model();

        Assert.True(model.Can(Web, "list", "", "pods", "shop").Allowed);
        Assert.True(model.Can(Web, "get", "", "pods/log", "shop").Allowed); // a subresource named in the rule
        Assert.False(model.Can(Web, "delete", "", "pods", "shop").Allowed);
        Assert.False(model.Can(Web, "list", "", "pods", "other").Allowed);
        Assert.False(model.Can(Web, "get", "", "pods/exec", "shop").Allowed);
    }

    [Fact]
    public void TheAnswer_SaysWhichBindingAndRoleAllowIt()
    {
        var answer = Model().Can(Web, "watch", "", "pods", "shop");

        var (grant, rule) = Assert.Single(answer.Because);
        Assert.Equal("RoleBinding shop/web-reads-pods", grant.BindingLabel);
        Assert.Equal("pod-reader", grant.RoleName);
        Assert.Contains("watch", rule.Summary);
    }

    [Fact]
    public void ResourceNames_LimitARuleToThoseObjects()
    {
        var model = Model();

        Assert.True(model.Can(Web, "get", "", "secrets", "shop", "web-tls").Allowed);
        Assert.False(model.Can(Web, "get", "", "secrets", "shop", "db-password").Allowed);
        Assert.False(model.Can(Web, "get", "", "secrets", "shop").Allowed); // any secret: not by a named rule
    }

    [Fact]
    public void ARoleBindingToAClusterRole_GrantsOnlyInItsNamespace()
    {
        var model = Model();
        var ci = new RbacSubject("User", "ci");

        Assert.True(model.Can(ci, "patch", "apps", "deployments", "shop").Allowed);
        Assert.True(model.Can(ci, "update", "apps", "deployments/scale", "shop").Allowed);
        Assert.False(model.Can(ci, "patch", "apps", "deployments", "other").Allowed);
        Assert.False(model.Can(ci, "patch", "", "deployments", "shop").Allowed); // wrong API group
    }

    [Fact]
    public void BuiltInGroups_Apply()
    {
        // system:authenticated is bound cluster-wide: every user and service account gets it
        var answer = Model().Can(Web, "list", "", "nodes", null);

        Assert.True(answer.Allowed);
        Assert.Equal("system:authenticated", answer.Because[0].Grant.Subject.Name);
        Assert.False(Model().Can(new RbacSubject("Group", "nobody"), "list", "", "nodes", null).Allowed);
    }

    [Fact]
    public void ABindingToAMissingRole_GrantsNothing_ButIsListed()
    {
        var model = Model();
        var bob = new RbacSubject("User", "bob");

        Assert.False(model.Can(bob, "get", "", "pods", "shop").Allowed);
        var (_, grants) = model.Subjects("shop").Single(s => s.Subject == bob);
        Assert.Null(Assert.Single(grants).Role);
    }

    [Fact]
    public void WhoCan_ListsEverySubjectAllowed()
    {
        var who = Model().WhoCan("get", "", "pods", "shop").Select(x => x.Subject.Label).Distinct();

        Assert.Equal(["shop/web"], who);
    }

    [Theory]
    [InlineData("*", "deployments", true)]
    [InlineData("deployments/*", "deployments/scale", true)]
    [InlineData("*/scale", "statefulsets/scale", true)]
    [InlineData("deployments", "deployments/scale", false)]
    public void Wildcards_MatchAsTheApiServerDoes(string ruleResource, string asked, bool allowed) =>
        Assert.Equal(allowed, new RbacRule(["get"], ["apps"], [ruleResource], []).Allows("get", "apps", asked, null));
}
