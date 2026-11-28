using KubePilot.Clusters;
using KubePilot.Services;
using PutridParrot.Results;

namespace KubePilot.Core.Tests;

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
}
