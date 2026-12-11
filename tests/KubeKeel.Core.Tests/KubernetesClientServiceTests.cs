using KubeKeel.Clusters;
using KubeKeel.Services;
using PutridParrot.Results;

namespace KubeKeel.Core.Tests;

public class KubernetesClientServiceTests
{
    [Fact]
    public void StartsOnKubeConfigCurrentContextAndNamespace()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u", ns: "apps"));
        using var manager = new ClusterManager([path]);

        var service = new KubernetesClientService(manager);

        Assert.Equal("dev", service.GetCurrentContext());
        Assert.Equal("apps", service.GetCurrentNamespace());
    }

    [Fact]
    public void UseContext_SwitchesContextAndNamespace()
    {
        using var temp = new TempKubeConfig();
        var a = temp.Write("a", TempKubeConfig.SingleContext("a", "ca", "ua", ns: "one"));
        var b = temp.Write("b", TempKubeConfig.SingleContext("b", "cb", "ub"));
        using var manager = new ClusterManager([a, b]);
        var service = new KubernetesClientService(manager);

        service.UseContext("b", "two");

        Assert.Equal("b", service.GetCurrentContext());
        Assert.Equal("two", service.GetCurrentNamespace());

        service.SetNamespace(null);
        Assert.Equal(string.Empty, service.GetCurrentNamespace());
    }

    [Fact]
    public void UseContext_DoesNotCreateANewConnectionPerSwitch()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u"));
        using var manager = new ClusterManager([path]);
        var service = new KubernetesClientService(manager);
        var connection = manager.GetConnection("dev");

        service.UseContext("dev", "a");
        service.SetNamespace("b");

        Assert.Same(connection, Assert.Single(manager.Connections));
    }

    [Fact]
    public void UseContext_UnknownContext_Throws()
    {
        using var manager = new ClusterManager([]);
        var service = new KubernetesClientService(manager);

        Assert.Throws<KeyNotFoundException>(() => service.UseContext("nope"));
    }

    [Fact]
    public async Task Requests_WithoutAnyContext_FailInsteadOfThrowing()
    {
        using var manager = new ClusterManager([]);
        var service = new KubernetesClientService(manager);

        var result = await service.GetNamespacesAsync();

        Assert.False(result.IsSuccess());
        Assert.Empty(result.Value.Items);
        Assert.Empty(await service.GetNamespaceNamesAsync());
    }

    [Fact]
    public void ContextChanged_IsRaisedOnlyWhenTheContextOrNamespaceChanges()
    {
        using var temp = new TempKubeConfig();
        var a = temp.Write("a", TempKubeConfig.SingleContext("a", "ca", "ua"));
        var b = temp.Write("b", TempKubeConfig.SingleContext("b", "cb", "ub"));
        using var manager = new ClusterManager([a, b]);
        var service = new KubernetesClientService(manager);
        var raised = 0;
        service.ContextChanged += (_, _) => raised++;

        service.UseContext("a");      // already active, no namespace: no change
        service.UseContext("b");
        service.UseContext("b", "ns");
        service.UseContext("b", "ns");

        Assert.Equal(2, raised);
    }

    [Fact]
    public void NamespaceChanged_IsRaisedOnlyWhenTheNamespaceChanges()
    {
        using var temp = new TempKubeConfig();
        var a = temp.Write("a", TempKubeConfig.SingleContext("a", "ca", "ua"));
        var b = temp.Write("b", TempKubeConfig.SingleContext("b", "cb", "ub"));
        using var manager = new ClusterManager([a, b]);
        var service = new KubernetesClientService(manager);
        var namespaces = new List<string>();
        var contextChanges = 0;
        service.NamespaceChanged += (_, _) => namespaces.Add(service.GetCurrentNamespace());
        service.ContextChanged += (_, _) => contextChanges++;

        service.SetNamespace("shop");
        service.SetNamespace("shop"); // same: no event
        service.SetNamespace("");     // all namespaces
        service.SetNamespace(null);   // still all: no event
        service.UseContext("b");      // context changes, namespace stays "all": no namespace event
        service.UseContext("b", "x");

        Assert.Equal(["shop", "", "x"], namespaces);
        Assert.Equal(2, contextChanges); // SetNamespace never raises ContextChanged
    }

    [Fact]
    public void EachContext_RemembersItsOwnNamespace()
    {
        using var temp = new TempKubeConfig();
        var a = temp.Write("a", TempKubeConfig.SingleContext("a", "ca", "ua", ns: "default-a"));
        var b = temp.Write("b", TempKubeConfig.SingleContext("b", "cb", "ub", ns: "default-b"));
        using var manager = new ClusterManager([a, b]);
        var service = new KubernetesClientService(manager);

        Assert.Equal("default-b", service.GetNamespaceFor("b")); // never used: the kubeconfig default

        service.UseContext("a", "default-a");
        service.SetNamespace("shop");
        service.UseContext("b", service.GetNamespaceFor("b"));
        service.SetNamespace(null); // all namespaces in b

        Assert.Equal("shop", service.GetNamespaceFor("a"));
        Assert.Equal("", service.GetNamespaceFor("b"));
        Assert.Equal("", service.GetNamespaceFor("unknown"));
    }

    [Fact]
    public void Namespaces_SurviveARestart_ViaSettings()
    {
        using var temp = new TempKubeConfig();
        var a = temp.Write("a", TempKubeConfig.SingleContext("a", "ca", "ua", ns: "default-a"));
        var b = temp.Write("b", TempKubeConfig.SingleContext("b", "cb", "ub"));
        var settingsFile = Path.Combine(temp.Directory, "settings.json");

        using (var manager = new ClusterManager([a, b]))
        {
            var service = new KubernetesClientService(manager, new Settings.SettingsService(settingsFile));
            service.SetNamespace("shop");          // a is the kubeconfig's current context
            service.SetNamespaceFor("b", "");      // all namespaces, for b
        }

        using (var manager = new ClusterManager([a, b]))
        {
            var restarted = new KubernetesClientService(manager, new Settings.SettingsService(settingsFile));

            Assert.Equal("shop", restarted.GetCurrentNamespace()); // starts in a's remembered namespace
            Assert.Equal("", restarted.GetNamespaceFor("b"));
        }
    }

    [Fact]
    public void ActiveContext_SurvivesARestart_ViaSettings_WithoutTouchingTheKubeConfig()
    {
        using var temp = new TempKubeConfig();
        var a = temp.Write("a", TempKubeConfig.SingleContext("a", "ca", "ua"));
        var b = temp.Write("b", TempKubeConfig.SingleContext("b", "cb", "ub", setCurrent: false));
        var settingsFile = Path.Combine(temp.Directory, "settings.json");
        var kubeConfigBefore = File.ReadAllText(a);

        using (var manager = new ClusterManager([a, b]))
        {
            var service = new KubernetesClientService(manager, new Settings.SettingsService(settingsFile));
            service.UseContext("b", "ops");
        }

        Assert.Equal(kubeConfigBefore, File.ReadAllText(a)); // current-context is still a

        using (var manager = new ClusterManager([a, b]))
        {
            var restarted = new KubernetesClientService(manager, new Settings.SettingsService(settingsFile));

            Assert.Equal("b", restarted.GetCurrentContext());
            Assert.Equal("ops", restarted.GetCurrentNamespace());
        }
    }

    [Fact]
    public void LastContext_ThatNoLongerExists_FallsBackToTheKubeConfigCurrentContext()
    {
        using var temp = new TempKubeConfig();
        var a = temp.Write("a", TempKubeConfig.SingleContext("a", "ca", "ua"));
        var settings = new Settings.SettingsService();
        settings.Update(s => s with { LastContext = "gone" });
        using var manager = new ClusterManager([a]);

        var service = new KubernetesClientService(manager, settings);

        Assert.Equal("a", service.GetCurrentContext());
    }

    [Fact]
    public void SetNamespaceFor_AppliesToTheActiveContextOnly()
    {
        using var temp = new TempKubeConfig();
        var a = temp.Write("a", TempKubeConfig.SingleContext("a", "ca", "ua"));
        var b = temp.Write("b", TempKubeConfig.SingleContext("b", "cb", "ub"));
        using var manager = new ClusterManager([a, b]);
        var service = new KubernetesClientService(manager);
        var events = 0;
        service.NamespaceChanged += (_, _) => events++;

        service.SetNamespaceFor("b", "ops");  // not active: remembered, nothing changes now
        Assert.Equal((0, ""), (events, service.GetCurrentNamespace()));
        Assert.Equal("ops", service.GetNamespaceFor("b"));

        service.SetNamespaceFor("a", "shop"); // active: applies (the header follows the event)
        Assert.Equal((1, "shop"), (events, service.GetCurrentNamespace()));
    }

    [Fact]
    public async Task Requests_ToUnreachableCluster_FailInsteadOfThrowing()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u")); // https://127.0.0.1:1
        using var manager = new ClusterManager([path]);
        var service = new KubernetesClientService(manager);

        var result = await service.GetNamespacesAsync();

        Assert.False(result.IsSuccess());
    }

    [Fact]
    public async Task GetNamespacesAsync_ForAnotherContext_UsesThatContextsConnection()
    {
        using var temp = new TempKubeConfig();
        var a = temp.Write("a", TempKubeConfig.SingleContext("a", "ca", "ua"));
        var b = temp.Write("b", TempKubeConfig.SingleContext("b", "cb", "ub", setCurrent: false));
        using var manager = new ClusterManager([a, b]);
        var service = new KubernetesClientService(manager);

        await service.GetNamespacesAsync("b");

        Assert.Equal("a", service.GetCurrentContext()); // the active context is untouched
        Assert.Contains(manager.Connections, c => c.Context.Name == "b");
    }

    [Fact]
    public async Task GetNamespaces_WhenTheClusterCantBeSignedInTo_IsAFailure_NotAnException()
    {
        // a credential plugin that can't run (as kubelogin can't before az login for a new sign-in profile)
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", TempKubeConfig.SingleContext("aks", "c", "u")
            .Replace("    token: token", "    exec:\n      apiVersion: client.authentication.k8s.io/v1beta1\n      command: kubekeel-no-such-plugin\n      args: [get-token]"));
        using var manager = new ClusterManager([path]);
        var service = new KubernetesClientService(manager);

        var result = await service.GetNamespacesAsync("aks");

        Assert.False(result.IsSuccess());
        Assert.Contains("kubekeel-no-such-plugin", ((IFailure)result).FailureMessage());
    }
}
