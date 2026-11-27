using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class ResourceWatcherPoolTests
{
    private static readonly ResourceType Pods = new()
    {
        Group = "", Version = "v1", Kind = "Pod", Plural = "pods", Namespaced = true, Verbs = ["list", "watch"]
    };

    private static readonly ResourceType Nodes = new()
    {
        Group = "", Version = "v1", Kind = "Node", Plural = "nodes", Namespaced = false, Verbs = ["list", "watch"]
    };

    private static FakeKubeApi Api() => new() { OnGet = _ => List("1") };

    [Fact]
    public async Task Acquire_SameTarget_SharesOneWatcher()
    {
        var api = Api();
        await using var pool = new ResourceWatcherPool(_ => api, linger: TimeSpan.Zero);

        using var first = pool.Acquire("dev", Pods, "apps");
        using var second = pool.Acquire("dev", Pods, "apps");

        Assert.Same(first.Watcher, second.Watcher);
        Assert.Equal(1, pool.Count);
    }

    [Fact]
    public async Task Acquire_DifferentNamespaceOrContext_GetsSeparateWatchers()
    {
        var api = Api();
        await using var pool = new ResourceWatcherPool(_ => api, linger: TimeSpan.Zero);

        using var apps = pool.Acquire("dev", Pods, "apps");
        using var all = pool.Acquire("dev", Pods);
        using var otherCluster = pool.Acquire("prod", Pods, "apps");

        Assert.NotSame(apps.Watcher, all.Watcher);
        Assert.NotSame(apps.Watcher, otherCluster.Watcher);
        Assert.Equal(3, pool.Count);
    }

    [Fact]
    public async Task Acquire_ClusterScopedType_IgnoresNamespace()
    {
        var api = Api();
        await using var pool = new ResourceWatcherPool(_ => api, linger: TimeSpan.Zero);

        using var a = pool.Acquire("dev", Nodes, "apps");
        using var b = pool.Acquire("dev", Nodes);

        Assert.Same(a.Watcher, b.Watcher);
    }

    [Fact]
    public async Task Release_LastLease_StopsTheWatcher()
    {
        var api = Api();
        await using var pool = new ResourceWatcherPool(_ => api, linger: TimeSpan.Zero);
        var first = pool.Acquire("dev", Pods);
        var second = pool.Acquire("dev", Pods);
        var watcher = first.Watcher;

        first.Dispose();
        first.Dispose(); // double-dispose must not release twice
        Assert.Equal(1, pool.Count);

        second.Dispose();
        Assert.Equal(0, pool.Count);
        await Eventually.TrueAsync(() => watcher.Status == WatcherStatus.Stopped);
    }

    [Fact]
    public async Task Release_WithLinger_ReAcquiringKeepsTheSameWatcher()
    {
        var api = Api();
        await using var pool = new ResourceWatcherPool(_ => api, linger: TimeSpan.FromMilliseconds(200));
        var lease = pool.Acquire("dev", Pods);
        var watcher = lease.Watcher;

        lease.Dispose();
        using var again = pool.Acquire("dev", Pods);
        await Task.Delay(400); // past the linger

        Assert.Same(watcher, again.Watcher);
        Assert.Equal(1, pool.Count);
        Assert.NotEqual(WatcherStatus.Stopped, watcher.Status);
    }

    [Fact]
    public async Task Release_WithLinger_StopsAfterTheLinger()
    {
        var api = Api();
        await using var pool = new ResourceWatcherPool(_ => api, linger: TimeSpan.FromMilliseconds(50));
        var lease = pool.Acquire("dev", Pods);

        lease.Dispose();

        Assert.Equal(1, pool.Count); // still lingering
        await Eventually.TrueAsync(() => pool.Count == 0);
    }
}
