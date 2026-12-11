using System.Net;
using KubeKeel.Api;
using KubeKeel.Resources;
using KubeKeel.Services;

namespace KubeKeel.UI.Tests;

public class NamespaceListTests
{
    // list only: the watcher polls (slowly) rather than opening a watch the fake can't serve
    private static readonly ResourceType Namespaces = new() { Group = "", Version = "v1", Kind = "Namespace", Plural = "namespaces", Namespaced = false, Verbs = ["list"] };

    private sealed class FixedDiscovery(DiscoveryResult result) : IApiDiscovery
    {
        public Task<DiscoveryResult> GetAsync(string contextName, bool refresh = false, CancellationToken cancellationToken = default) => Task.FromResult(result);
        public event EventHandler<string>? Refreshed { add { } remove { } }
    }

    private static async Task<(NamespaceList List, ResourceWatcherPool Pool)> OpenAsync(RecordingApi api)
    {
        var pool = new ResourceWatcherPool(_ => api, linger: TimeSpan.Zero, backoff: _ => TimeSpan.Zero, pollInterval: TimeSpan.FromHours(1));
        var list = await NamespaceList.OpenAsync(pool, new FixedDiscovery(new DiscoveryResult([Namespaces], [])), "aks");
        return (list, pool);
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    [Fact]
    public async Task NotSignedIn_IsAnError_ThatSaysSo_NotAnException()
    {
        // what a sign-in profile that hasn't been signed in to gives: the credential plugin's explained 401
        var api = new RecordingApi
        {
            OnGet = _ => throw new KubeApiException(HttpStatusCode.Unauthorized,
                "Signing in to aks failed: \"kubelogin\" said: Please run 'az login' to setup account.", "CredentialPlugin")
        };
        var (list, pool) = await OpenAsync(api);
        using var _ = list;
        await using var __ = pool;

        await Until(() => list.Error is not null);

        Assert.True(list.NotSignedIn);
        Assert.Contains("az login", list.Error);
        Assert.Empty(list.Names);
        Assert.Null(list.Exists("shop")); // not known: nothing was listed
    }

    [Fact]
    public async Task NotAllowedToList_IsAnError_ButNotASignInProblem()
    {
        var api = new RecordingApi { OnGet = _ => throw new KubeApiException(HttpStatusCode.Forbidden, "namespaces is forbidden") };
        var (list, pool) = await OpenAsync(api);
        using var _ = list;
        await using var __ = pool;

        await Until(() => list.Error is not null);

        Assert.False(list.NotSignedIn);
    }

    [Fact]
    public async Task Listed_ATypedNamespaceThatIsntThere_IsOfferedButNotFound()
    {
        var api = new RecordingApi
        {
            OnGet = _ => RecordingApi.Json("""
                {"metadata":{"resourceVersion":"1"},"items":[{"metadata":{"name":"shop"}},{"metadata":{"name":"default"}}]}
                """)
        };
        var (list, pool) = await OpenAsync(api);
        using var _ = list;
        await using var __ = pool;

        await Until(() => list.Listed);

        Assert.Equal(["default", "shop"], list.Names);
        Assert.True(list.Exists("shop"));
        Assert.False(list.Exists("shopp"));
        Assert.Equal(["default", "shop", "shopp"], list.NamesWith("shopp")); // the typed one shows, so the pickers can select it
        Assert.Null(list.Error);
    }
}
