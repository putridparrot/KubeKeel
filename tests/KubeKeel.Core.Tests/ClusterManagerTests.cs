using KubeKeel.Clusters;

namespace KubeKeel.Core.Tests;

public class ClusterManagerTests
{
    [Fact]
    public void GetConnection_CreatesClientForContext()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u", "https://dev.example:6443", ns: "apps"));
        using var manager = new ClusterManager([path]);

        var connection = manager.GetConnection("dev");

        Assert.Equal("dev", connection.Context.Name);
        Assert.Equal(new Uri("https://dev.example:6443"), connection.Client.BaseUri);
        Assert.Equal("apps", connection.Configuration.Namespace);
    }

    [Fact]
    public async Task Requests_GiveUpConnectingAfterTheConnectTimeout()
    {
        // a listener that's there to connect to: only the (zero) timeout can make the connect fail
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            using var temp = new TempKubeConfig();
            var path = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u", $"https://127.0.0.1:{port}"));
            var asked = 0;
            using var manager = new ClusterManager([path], () => { asked++; return TimeSpan.Zero; });

            var error = await Assert.ThrowsAnyAsync<Exception>(() => manager.GetConnection("dev").Api.GetAsync("/api/v1"));

            Assert.True(asked > 0, "the connect timeout should be read for each connection attempt");
            Assert.Contains("Couldn't reach 127.0.0.1", Flatten(error));
        }
        finally
        {
            listener.Stop();
        }
    }

    private static string Flatten(Exception e) => e.InnerException is null ? e.Message : e.Message + " | " + Flatten(e.InnerException);

    [Fact]
    public void GetConnection_IsSharedForTheSameContext()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u"));
        using var manager = new ClusterManager([path]);

        Assert.Same(manager.GetConnection("dev"), manager.GetConnection("dev"));
        Assert.Single(manager.Connections);
    }

    [Fact]
    public void GetConnection_SupportsSeveralClustersAtOnce()
    {
        using var temp = new TempKubeConfig();
        var a = temp.Write("a", TempKubeConfig.SingleContext("a", "ca", "ua", "https://a.example:6443"));
        var b = temp.Write("b", TempKubeConfig.SingleContext("b", "cb", "ub", "https://b.example:6443"));
        using var manager = new ClusterManager([a, b]);

        var first = manager.GetConnection("a");
        var second = manager.GetConnection("b");

        Assert.NotSame(first.Client, second.Client);
        Assert.Equal(new Uri("https://a.example:6443"), first.Client.BaseUri);
        Assert.Equal(new Uri("https://b.example:6443"), second.Client.BaseUri);
        Assert.Equal(2, manager.Connections.Count);
    }

    [Fact]
    public void GetConnection_UnknownContext_Throws()
    {
        using var manager = new ClusterManager([]);

        Assert.Throws<KeyNotFoundException>(() => manager.GetConnection("nope"));
        Assert.False(manager.TryGetConnection("nope", out var connection));
        Assert.Null(connection);
    }

    [Fact]
    public void CurrentContextName_IsNullWhenKubeConfigPointsAtMissingContext()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u").Replace("current-context: dev", "current-context: gone"));
        using var manager = new ClusterManager([path]);

        Assert.Null(manager.CurrentContextName);
    }

    [Fact]
    public void Reload_UnchangedContext_KeepsConnectionAndRaisesNoEvent()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u"));
        using var manager = new ClusterManager([path]);
        var before = manager.GetConnection("dev");
        var raised = 0;
        manager.ContextsChanged += (_, _) => raised++;

        manager.Reload();

        Assert.Same(before, manager.GetConnection("dev"));
        Assert.Equal(0, raised);
    }

    [Fact]
    public void Reload_ChangedCredentials_ReplacesConnection()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u", token: "old"));
        using var manager = new ClusterManager([path]);
        var before = manager.GetConnection("dev");
        var raised = 0;
        manager.ContextsChanged += (_, _) => raised++;

        temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u", token: "rotated"));
        manager.Reload();

        Assert.NotSame(before, manager.GetConnection("dev"));
        Assert.Equal(1, raised);
    }

    [Fact]
    public void Reload_RemovedContext_DropsConnectionButKeepsOthers()
    {
        using var temp = new TempKubeConfig();
        var a = temp.Write("a", TempKubeConfig.SingleContext("a", "ca", "ua"));
        var b = temp.Write("b", TempKubeConfig.SingleContext("b", "cb", "ub"));
        using var manager = new ClusterManager([a, b]);
        var keep = manager.GetConnection("a");
        manager.GetConnection("b");

        File.Delete(b);
        manager.Reload();

        Assert.Equal(["a"], manager.Contexts.Select(c => c.Name));
        Assert.Same(keep, Assert.Single(manager.Connections));
        Assert.False(manager.TryGetConnection("b", out _));
    }

    [Fact]
    public void Reload_NewContext_IsAvailable()
    {
        using var temp = new TempKubeConfig();
        var a = temp.Write("a", TempKubeConfig.SingleContext("a", "ca", "ua"));
        var b = Path.Combine(temp.Directory, "b");
        using var manager = new ClusterManager([a, b]);
        var raised = 0;
        manager.ContextsChanged += (_, _) => raised++;

        temp.Write("b", TempKubeConfig.SingleContext("b", "cb", "ub"));
        manager.Reload();

        Assert.Equal(["a", "b"], manager.Contexts.Select(c => c.Name));
        Assert.True(manager.TryGetConnection("b", out _));
        Assert.Equal(1, raised);
    }

    [Fact]
    public void Disconnect_ClosesOnlyThatConnection()
    {
        using var temp = new TempKubeConfig();
        var a = temp.Write("a", TempKubeConfig.SingleContext("a", "ca", "ua"));
        var b = temp.Write("b", TempKubeConfig.SingleContext("b", "cb", "ub"));
        using var manager = new ClusterManager([a, b]);
        manager.GetConnection("a");
        var keep = manager.GetConnection("b");

        Assert.True(manager.Disconnect("a"));
        Assert.False(manager.Disconnect("a"));

        Assert.Same(keep, Assert.Single(manager.Connections));
    }
}
