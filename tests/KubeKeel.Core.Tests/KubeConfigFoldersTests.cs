using KubeKeel.Clusters;

namespace KubeKeel.Core.Tests;

public class KubeConfigFoldersTests
{
    [Fact]
    public void WatchedFolderPaths_ReadsKubeconfigLikeFilesOnly()
    {
        using var temp = new TempKubeConfig();
        var folder = Path.Combine(temp.Directory, "team");
        temp.Write(Path.Combine("team", "dev.yaml"), TempKubeConfig.SingleContext("dev", "c1", "u1"));
        temp.Write(Path.Combine("team", "config"), TempKubeConfig.SingleContext("tst", "c2", "u2"));
        temp.Write(Path.Combine("team", "prod.kubeconfig"), TempKubeConfig.SingleContext("prod", "c3", "u3"));
        temp.Write(Path.Combine("team", "notes.txt"), "contexts: clusters: (not a kubeconfig)");
        temp.Write(Path.Combine("team", "values.yaml"), "replicas: 3"); // YAML, but not a kubeconfig
        temp.Write(Path.Combine("team", ".hidden.yaml"), TempKubeConfig.SingleContext("hidden", "c4", "u4"));
        temp.Write(Path.Combine("team", "sub", "deep.yaml"), TempKubeConfig.SingleContext("deep", "c5", "u5"));

        var files = KubeConfigLoader.WatchedFolderPaths(folder).Select(Path.GetFileName);

        Assert.Equal(["config", "dev.yaml", "prod.kubeconfig"], files);
    }

    [Fact]
    public void WatchedFolderPaths_IsEmptyForAMissingFolder() =>
        Assert.Empty(KubeConfigLoader.WatchedFolderPaths(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));

    [Fact]
    public void ClusterManager_ReadsWatchedFolders_AfterTheUsersOwn()
    {
        using var temp = new TempKubeConfig();
        var own = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u", server: "https://own:6443"));
        var folder = Path.Combine(temp.Directory, "team");
        temp.Write(Path.Combine("team", "dev.yaml"), TempKubeConfig.SingleContext("dev", "c", "u", server: "https://team:6443"));
        temp.Write(Path.Combine("team", "tst.yaml"), TempKubeConfig.SingleContext("tst", "c2", "u2"));
        var folders = new List<string>();
        using var manager = new ClusterManager([own], watchedFolders: () => folders);

        Assert.DoesNotContain(manager.Contexts, c => c.Name == "tst");

        folders.Add(folder);
        manager.Reload();

        Assert.Contains(manager.Contexts, c => c.Name == "tst");
        Assert.Equal("https://own:6443", manager.Contexts.Single(c => c.Name == "dev").Server); // the user's own wins a clash
        Assert.Equal(Path.GetFullPath(folder), manager.WatchedFolderOf(manager.Contexts.Single(c => c.Name == "tst")));
        Assert.Null(manager.WatchedFolderOf(manager.Contexts.Single(c => c.Name == "dev")));
    }

    [Fact]
    public void ClusterManager_ReadsAFileOnce_WhenAWatchedFolderHoldsTheUsersOwn()
    {
        using var temp = new TempKubeConfig();
        var own = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u"));
        using var manager = new ClusterManager([own], watchedFolders: () => [temp.Directory, temp.Directory]);

        Assert.Single(manager.KubeConfigPaths);
        Assert.Single(manager.WatchedFolders);
    }

    [Fact]
    public async Task Watcher_CallsBackOnce_ForABurstOfChanges()
    {
        using var temp = new TempKubeConfig();
        var calls = 0;
        var called = new TaskCompletionSource();
        using var watcher = new KubeConfigWatcher([], [temp.Directory], () =>
        {
            Interlocked.Increment(ref calls);
            called.TrySetResult();
        }, TimeSpan.FromMilliseconds(300));

        for (var i = 0; i < 5; i++)
        {
            temp.Write("dev.yaml", TempKubeConfig.SingleContext($"dev{i}", "c", "u"));
        }

        await called.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(800); // anything still to come would have fired by now
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Watcher_SeesAWatchedFile_ButNotItsNeighbours()
    {
        using var temp = new TempKubeConfig();
        var config = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u"));
        var called = new TaskCompletionSource();
        using var watcher = new KubeConfigWatcher([config], [], () => called.TrySetResult(), TimeSpan.FromMilliseconds(200));

        temp.Write("other.txt", "not watched");
        await Task.Delay(700);
        Assert.False(called.Task.IsCompleted);

        temp.Write("config", TempKubeConfig.SingleContext("tst", "c", "u"));
        await called.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Watcher_SkipsFoldersThatDoNotExist()
    {
        using var watcher = new KubeConfigWatcher([Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "config")],
            [Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))], () => { });

        Assert.Equal(0, watcher.Count);
    }
}
