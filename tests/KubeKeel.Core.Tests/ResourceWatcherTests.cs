using System.Net;
using KubeKeel.Api;
using KubeKeel.Resources;
using static KubeKeel.Core.Tests.FakeKubeApi;

namespace KubeKeel.Core.Tests;

public class ResourceWatcherTests
{
    private static readonly ResourceType Pods = new()
    {
        Group = "", Version = "v1", Kind = "Pod", Plural = "pods", Namespaced = true, Verbs = ["list", "watch"]
    };

    private static readonly ResourceType Nodes = new()
    {
        Group = "", Version = "v1", Kind = "Node", Plural = "nodes", Namespaced = false, Verbs = ["list", "watch"]
    };

    private static ResourceWatcher Create(FakeKubeApi api, ResourceType? type = null, string? ns = null) =>
        new(() => api, type ?? Pods, ns, backoff: _ => TimeSpan.Zero);

    private static string[] Names(ResourceWatcher watcher) => watcher.Snapshot().Select(p => p.Key).Order().ToArray();

    [Fact]
    public async Task Lists_ThenWatchesFromTheListsResourceVersion()
    {
        var api = new FakeKubeApi { OnGet = _ => List("100", null, Pod("a"), Pod("b")) };
        await using var watcher = Create(api);

        watcher.Start();
        var watch = await api.NextWatchAsync();

        Assert.Equal(WatcherStatus.Synced, watcher.Status);
        Assert.Equal(["default/a", "default/b"], Names(watcher));
        Assert.Equal("/api/v1/pods?limit=500", Assert.Single(api.Gets));
        Assert.StartsWith("/api/v1/pods?watch=true&allowWatchBookmarks=true", watch.Path);
        Assert.EndsWith("&resourceVersion=100", watch.Path);
        Assert.All(watcher.Snapshot(), p => Assert.Equal("Pod", p.Kind));
    }

    [Fact]
    public async Task AppliesAddedModifiedAndDeleted()
    {
        var api = new FakeKubeApi { OnGet = _ => List("100", null, Pod("a")) };
        await using var watcher = Create(api);
        watcher.Start();
        var watch = await api.NextWatchAsync();

        watch.Send(WatchEvent.Added, Pod("b", resourceVersion: "101"));
        watch.Send(WatchEvent.Modified, Pod("a", resourceVersion: "102", phase: "Failed"));
        watch.Send(WatchEvent.Deleted, Pod("b", resourceVersion: "103"));

        await Eventually.TrueAsync(() => watcher.ResourceVersion == "103");
        Assert.Equal(["default/a"], Names(watcher));
        Assert.True(watcher.TryGet("default/a", out var a));
        Assert.Equal("Failed", a!.GetString("status", "phase"));
    }

    [Fact]
    public async Task StreamEnd_ReWatchesFromLastVersionWithoutReListing()
    {
        var api = new FakeKubeApi { OnGet = _ => List("100", null, Pod("a")) };
        await using var watcher = Create(api);
        watcher.Start();
        var first = await api.NextWatchAsync();

        first.Send(WatchEvent.Added, Pod("b", resourceVersion: "150"));
        first.End();
        var second = await api.NextWatchAsync();

        Assert.EndsWith("&resourceVersion=150", second.Path);
        Assert.Equal(1, watcher.ListCount);
        Assert.Equal(["default/a", "default/b"], Names(watcher));
    }

    [Fact]
    public async Task Bookmark_AdvancesTheResumeVersionOnly()
    {
        var api = new FakeKubeApi { OnGet = _ => List("100", null, Pod("a")) };
        await using var watcher = Create(api);
        watcher.Start();
        var first = await api.NextWatchAsync();
        var versionBefore = watcher.Version;

        first.Send(WatchEvent.Bookmark, """{"metadata":{"resourceVersion":"500"}}""");
        first.End();
        var second = await api.NextWatchAsync();

        Assert.EndsWith("&resourceVersion=500", second.Path);
        Assert.Equal(["default/a"], Names(watcher));
        Assert.Equal(versionBefore, watcher.Version); // bookmarks don't count as a change
    }

    [Fact]
    public async Task GoneErrorEvent_ReListsAndDropsStaleItems()
    {
        var lists = 0;
        var api = new FakeKubeApi
        {
            OnGet = _ => ++lists == 1 ? List("100", null, Pod("a"), Pod("old")) : List("900", null, Pod("a"), Pod("new"))
        };
        await using var watcher = Create(api);
        watcher.Start();
        var first = await api.NextWatchAsync();

        first.Send(WatchEvent.Error, Status(HttpStatusCode.Gone, "too old resource version"));
        var second = await api.NextWatchAsync();

        Assert.Equal(2, watcher.ListCount);
        Assert.EndsWith("&resourceVersion=900", second.Path);
        Assert.Equal(["default/a", "default/new"], Names(watcher));
        Assert.Equal(WatcherStatus.Synced, watcher.Status);
    }

    [Fact]
    public async Task GoneWhenOpeningWatch_ReLists()
    {
        var watchesOpened = 0;
        var api = new FakeKubeApi
        {
            OnGet = _ => List("100", null, Pod("a")),
            OnWatchOpen = _ => ++watchesOpened == 1 ? new KubeApiException(HttpStatusCode.Gone, "expired") : null
        };
        await using var watcher = Create(api);

        watcher.Start();
        await api.NextWatchAsync();

        Assert.Equal(2, watcher.ListCount);
    }

    [Fact]
    public async Task ConnectionFailure_ReportsReconnectingThenRecovers()
    {
        var failGets = true;
        var api = new FakeKubeApi
        {
            OnGet = _ => failGets ? throw new HttpRequestException("connection refused") : List("100", null, Pod("a"))
        };
        var retried = new TaskCompletionSource();
        await using var watcher = new ResourceWatcher(() => api, Pods, backoff: _ =>
        {
            retried.TrySetResult();
            return TimeSpan.FromMilliseconds(50);
        });

        watcher.Start();
        await retried.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(WatcherStatus.Reconnecting, watcher.Status);
        Assert.Equal("connection refused", watcher.LastError);

        failGets = false;
        await api.NextWatchAsync();

        Assert.Equal(WatcherStatus.Synced, watcher.Status);
        Assert.Null(watcher.LastError);
        Assert.Equal(["default/a"], Names(watcher));
    }

    [Fact]
    public async Task Forbidden_ReportsDeniedAndDoesNotRetry_UntilResync()
    {
        var allowed = false;
        var gets = 0;
        var api = new FakeKubeApi
        {
            OnGet = _ =>
            {
                Interlocked.Increment(ref gets);
                return allowed ? List("100", null, Pod("a")) : throw new KubeApiException(HttpStatusCode.Forbidden, "nodes is forbidden");
            }
        };
        await using var watcher = Create(api, Nodes); // backoff zero: a retry loop would show up as many gets

        watcher.Start();
        await Eventually.TrueAsync(() => watcher.Status == WatcherStatus.Denied);
        await Task.Delay(200);

        Assert.Equal(1, gets);
        Assert.Equal("nodes is forbidden", watcher.LastError);
        Assert.False(watcher.NotSignedIn); // not allowed, not signed out

        // a refresh tries again (permissions may have been granted meanwhile)
        allowed = true;
        watcher.Resync();
        await api.NextWatchAsync();

        Assert.Equal(WatcherStatus.Synced, watcher.Status);
        Assert.Equal(2, gets);
    }

    [Fact]
    public async Task NotSignedIn_ReportsDenied_ButTriesAgain_SoSigningInBringsItBack()
    {
        var signedIn = false;
        var api = new FakeKubeApi
        {
            OnGet = _ => signedIn ? List("100", null, Pod("a")) : throw new KubeApiException(HttpStatusCode.Unauthorized, "Sign in to Azure again (az login)")
        };
        await using var watcher = new ResourceWatcher(() => api, Pods, null, backoff: _ => TimeSpan.Zero) { SignInRetry = TimeSpan.FromMilliseconds(100) };

        watcher.Start();
        await Eventually.TrueAsync(() => watcher.Status == WatcherStatus.Denied);
        Assert.Equal("Sign in to Azure again (az login)", watcher.LastError);
        Assert.True(watcher.NotSignedIn);

        signedIn = true; // az login, in a terminal: no refresh needed
        await api.NextWatchAsync();
        Assert.Equal(WatcherStatus.Synced, watcher.Status);
        Assert.False(watcher.NotSignedIn);
    }

    [Fact]
    public async Task MetricsServiceUnavailable_ReportsUnavailableAndWaitsBeforeCheckingAgain()
    {
        var podMetrics = new ResourceType
        {
            Group = "metrics.k8s.io", Version = "v1beta1", Kind = "PodMetrics", Plural = "pods", Namespaced = true, Verbs = ["list"]
        };
        var available = false;
        var gets = 0;
        var api = new FakeKubeApi
        {
            OnGet = _ =>
            {
                Interlocked.Increment(ref gets);
                return available ? List("100", null) : throw new KubeApiException(HttpStatusCode.ServiceUnavailable, "the server is currently unable to handle the request");
            }
        };
        // backoff zero: the normal retry would hammer it; the long unavailable wait must win
        await using var watcher = new ResourceWatcher(() => api, podMetrics, backoff: _ => TimeSpan.Zero, unavailableRetry: TimeSpan.FromHours(1));

        watcher.Start();
        await Eventually.TrueAsync(() => watcher.Status == WatcherStatus.Unavailable);
        await Task.Delay(200);
        Assert.Equal(1, gets);

        available = true;
        watcher.Resync(); // checks now
        await Eventually.TrueAsync(() => watcher.Status == WatcherStatus.Synced);
        Assert.Equal(2, gets);
    }

    [Fact]
    public async Task ServiceUnavailable_ForACoreType_IsRetriedNormally()
    {
        var gets = 0;
        var api = new FakeKubeApi
        {
            OnGet = _ => Interlocked.Increment(ref gets) < 3
                ? throw new KubeApiException(HttpStatusCode.ServiceUnavailable, "busy")
                : List("100", null, Pod("a"))
        };
        await using var watcher = Create(api);

        watcher.Start();
        await api.NextWatchAsync();

        Assert.Equal(WatcherStatus.Synced, watcher.Status);
        Assert.Equal(3, gets);
    }

    [Fact]
    public async Task DroppedWatch_ReListsAfterBackoff_KeepingLastKnownItemsMeanwhile()
    {
        var api = new FakeKubeApi { OnGet = _ => List("100", null, Pod("a")) };
        await using var watcher = Create(api);
        watcher.Start();
        var first = await api.NextWatchAsync();

        first.Fail(new IOException("connection reset"));
        await api.NextWatchAsync();

        Assert.Equal(2, watcher.ListCount);
        Assert.Equal(["default/a"], Names(watcher));
    }

    [Fact]
    public async Task Paging_FollowsContinueTokensAndUsesLastPagesVersion()
    {
        var api = new FakeKubeApi
        {
            OnGet = path => path.Contains("continue=")
                ? List("200", null, Pod("c"))
                : List("100", "next-page", Pod("a"), Pod("b"))
        };
        await using var watcher = Create(api);

        watcher.Start();
        var watch = await api.NextWatchAsync();

        Assert.Equal(["/api/v1/pods?limit=500", "/api/v1/pods?limit=500&continue=next-page"], api.Gets);
        Assert.Equal(["default/a", "default/b", "default/c"], Names(watcher));
        Assert.EndsWith("&resourceVersion=200", watch.Path);
    }

    [Fact]
    public async Task Namespace_ScopesNamespacedTypes_AndIsIgnoredForClusterScopedTypes()
    {
        var api = new FakeKubeApi { OnGet = _ => List("1") };
        await using var pods = Create(api, Pods, "apps");
        await using var nodes = Create(api, Nodes, "apps");

        pods.Start();
        await api.NextWatchAsync();
        nodes.Start();
        await api.NextWatchAsync();

        Assert.Contains("/api/v1/namespaces/apps/pods?limit=500", api.Gets);
        Assert.Contains("/api/v1/nodes?limit=500", api.Gets);
        Assert.Null(nodes.Namespace);
    }

    [Fact]
    public async Task Resync_ForcesAFreshList()
    {
        var api = new FakeKubeApi { OnGet = _ => List("100", null, Pod("a")) };
        await using var watcher = Create(api);
        watcher.Start();
        await api.NextWatchAsync();

        watcher.Resync();
        await api.NextWatchAsync();

        Assert.Equal(2, watcher.ListCount);
    }

    [Fact]
    public async Task Changed_IsRaisedForUpdates()
    {
        var api = new FakeKubeApi { OnGet = _ => List("100") };
        await using var watcher = Create(api);
        var changes = 0;
        watcher.Changed += (_, _) => Interlocked.Increment(ref changes);
        watcher.Start();
        var watch = await api.NextWatchAsync();
        var before = Volatile.Read(ref changes);

        watch.Send(WatchEvent.Added, Pod("a", resourceVersion: "101"));

        await Eventually.TrueAsync(() => Volatile.Read(ref changes) > before);
    }

    [Fact]
    public async Task ListOnlyType_IsPolledInsteadOfWatched()
    {
        var api = new FakeKubeApi { OnGet = _ => List("1", null, Pod("a")) };
        var listOnly = Pods with { Verbs = ["get", "list"] }; // e.g. metrics.k8s.io or componentstatuses
        await using var watcher = new ResourceWatcher(() => api, listOnly, backoff: _ => TimeSpan.Zero,
            pollInterval: TimeSpan.FromMilliseconds(20));

        watcher.Start();
        await Eventually.TrueAsync(() => watcher.ListCount >= 3);

        Assert.True(watcher.IsPolling);
        Assert.Empty(api.Watches);
        Assert.Equal(WatcherStatus.Synced, watcher.Status);
        Assert.Equal(["default/a"], Names(watcher));
    }

    [Fact]
    public async Task Dispose_StopsTheWatcher()
    {
        var api = new FakeKubeApi { OnGet = _ => List("100") };
        var watcher = Create(api);
        watcher.Start();
        await api.NextWatchAsync();

        await watcher.DisposeAsync();

        Assert.Equal(WatcherStatus.Stopped, watcher.Status);
    }
}
