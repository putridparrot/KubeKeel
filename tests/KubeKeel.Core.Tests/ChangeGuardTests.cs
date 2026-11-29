using System.Text.Json;
using KubeKeel.Api;
using KubeKeel.Changes;
using KubeKeel.Clusters;

namespace KubeKeel.Core.Tests;

public class ChangeGuardTests
{
    private DateTimeOffset _now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private ChangeGuard Guard(params string[] protectedContexts) => new(() => protectedContexts, () => _now);

    private static readonly string DeploymentJson = """
        {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"shop","managedFields":[{"manager":"kubectl"}]},
         "spec":{"replicas":2,"template":{"spec":{"containers":[{"name":"api","image":"a:1"}]}}}}
        """;

    [Fact]
    public void AProtectedContext_IsLocked_UntilUnlocked_ForAWhile()
    {
        var guard = Guard("prod");

        Assert.True(guard.IsAllowed("dev"));
        Assert.False(guard.IsAllowed("prod"));

        guard.Unlock("prod");
        Assert.True(guard.IsAllowed("prod"));
        Assert.Equal(_now + ChangeGuard.UnlockFor, guard.UnlockedUntil("prod"));

        _now += ChangeGuard.UnlockFor + TimeSpan.FromSeconds(1); // locks itself again
        Assert.False(guard.IsAllowed("prod"));

        guard.Unlock("prod");
        guard.Lock("prod");
        Assert.False(guard.IsAllowed("prod"));
    }

    [Fact]
    public async Task Changes_ToALockedContext_AreRefused_ButDryRunsAndReadsAreNot()
    {
        var inner = new FakeKubeApi { OnGet = _ => FakeKubeApi.Json(DeploymentJson), OnPatch = _ => FakeKubeApi.Json("{}") };
        var log = new ChangeLog(null);
        var api = new GuardedKubeApi("prod", inner, Guard("prod"), log);

        var refused = await Assert.ThrowsAsync<ProtectedContextException>(() =>
            api.PatchAsync("/apis/apps/v1/namespaces/shop/deployments/web", PatchTypes.MergePatch, """{"spec":{"replicas":3}}"""));
        Assert.Contains("\"prod\" is protected", refused.Message);
        Assert.IsAssignableFrom<KubeApiException>(refused); // reported like any refusal
        await Assert.ThrowsAsync<ProtectedContextException>(() => api.DeleteAsync("/api/v1/namespaces/shop/pods/p"));
        await Assert.ThrowsAsync<ProtectedContextException>(() => api.PostAsync("/api/v1/namespaces/shop/pods", "{}"));

        await api.PatchAsync("/apis/apps/v1/namespaces/shop/deployments/web?dryRun=All", PatchTypes.MergePatch, "{}");
        await api.GetAsync("/apis/apps/v1/namespaces/shop/deployments/web");

        Assert.Single(inner.Patches); // only the dry run reached the server
        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task APatch_IsLogged_WithWhatWasThere_AndHowToUndoIt()
    {
        var inner = new FakeKubeApi { OnGet = _ => FakeKubeApi.Json(DeploymentJson), OnPatch = _ => FakeKubeApi.Json("{}") };
        var log = new ChangeLog(null);
        var api = new GuardedKubeApi("dev", inner, Guard(), log);

        await api.PatchAsync("/apis/apps/v1/namespaces/shop/deployments/web", PatchTypes.StrategicMerge, """{"spec":{"replicas":5}}""");

        var entry = Assert.Single(log.Entries);
        Assert.Equal(("dev", "patch", "patch deployments shop/web"), (entry.Context, entry.Verb, entry.What));
        Assert.Equal("""{"spec":{"replicas":2}}""", entry.Undo);
        Assert.DoesNotContain("managedFields", entry.Before);
    }

    [Fact]
    public async Task ASecret_IsLogged_WithoutItsContents()
    {
        var inner = new FakeKubeApi
        {
            OnGet = _ => FakeKubeApi.Json("""{"kind":"Secret","metadata":{"name":"db"},"data":{"password":"aHVudGVyMg=="}}"""),
            OnPatch = _ => FakeKubeApi.Json("{}")
        };
        var log = new ChangeLog(null);
        var api = new GuardedKubeApi("dev", inner, Guard(), log);

        await api.PatchAsync("/api/v1/namespaces/shop/secrets/db", PatchTypes.MergePatch, """{"stringData":{"password":"new"}}""");
        await api.PostAsync("/api/v1/namespaces/shop/configmaps", """{"kind":"Secret","metadata":{"name":"sneaky"},"stringData":{"k":"v"}}""");

        Assert.All(log.Entries, e => Assert.Null(e.Body));
        Assert.All(log.Entries, e => Assert.Null(e.Before));
        Assert.Equal("patch secrets shop/db", log.Entries[1].What);
        Assert.Empty(inner.Gets); // not even read
    }

    [Theory]
    [InlineData("delete", "/api/v1/namespaces/shop/pods/web-1", null, "delete pods shop/web-1")]
    [InlineData("create", "/api/v1/namespaces/shop/pods", """{"metadata":{"name":"debug"}}""", "create pods shop/debug")]
    [InlineData("patch", "/apis/apps/v1/namespaces/shop/deployments/web/scale", null, "patch deployments shop/web (scale)")]
    [InlineData("delete", "/api/v1/namespaces/old", null, "delete namespaces old")]
    [InlineData("patch", "/api/v1/nodes/n1", null, "patch nodes n1")]
    [InlineData("helm rollback", "shop/web to 3", null, "helm rollback shop/web to 3")]
    public void Changes_AreDescribedForPeople(string verb, string path, string? body, string expected) =>
        Assert.Equal(expected, ChangeLog.Describe(verb, path, body));

    [Fact]
    public void TheLog_IsKeptInAFile_NewestFirst_AndCapped()
    {
        using var temp = new TempKubeConfig();
        var file = Path.Combine(temp.Directory, "changes.jsonl");
        var log = new ChangeLog(file);

        for (var i = 0; i < ChangeLog.MaxEntries + 5; i++)
        {
            log.Record("dev", "delete", $"/api/v1/namespaces/shop/pods/p{i}", null, null, null, null);
        }

        var first = log.Entries[^1];
        log.MarkUndone(log.Entries[0].Id);
        var reread = new ChangeLog(file);

        Assert.Equal(ChangeLog.MaxEntries, reread.Entries.Count);
        Assert.Equal($"delete pods shop/p{ChangeLog.MaxEntries + 4}", reread.Entries[0].What);
        Assert.NotNull(reread.Entries[0].UndoneAt);
        Assert.Equal(first.Id, reread.Entries[^1].Id);
    }

    [Fact]
    public void Undo_IsOnlyOffered_WhereItCanBeWorkedOut()
    {
        var before = JsonDocument.Parse(DeploymentJson).RootElement;

        Assert.NotNull(GuardedKubeApi.UndoFor("/apis/apps/v1/namespaces/shop/deployments/web", PatchTypes.MergePatch, """{"spec":{"replicas":3}}""", before));
        Assert.Null(GuardedKubeApi.UndoFor("/apis/apps/v1/namespaces/shop/deployments/web", PatchTypes.Apply, "spec: {}", before));
        Assert.Null(GuardedKubeApi.UndoFor("/apis/apps/v1/namespaces/shop/deployments/web", PatchTypes.JsonPatch, "[]", before));
        Assert.Null(GuardedKubeApi.UndoFor("/api/v1/namespaces/shop/pods/p/ephemeralcontainers", PatchTypes.StrategicMerge, "{}", before));
        Assert.Null(GuardedKubeApi.UndoFor("/apis/apps/v1/namespaces/shop/deployments/web", PatchTypes.MergePatch, "{}", null));
    }
}
