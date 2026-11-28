using System.Net;
using KubePilot.Actions;
using KubePilot.Api;
using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class BulkActionsTests
{
    private static readonly ResourceType Deployments = new()
    {
        Group = "apps", Version = "v1", Kind = "Deployment", Plural = "deployments", Namespaced = true, Verbs = ["list", "patch", "delete"]
    };

    private static KubeObject Deployment(string name, bool paused = false) => new(Json("""
        {"metadata":{"name":"NAME","namespace":"shop"},"spec":{"replicas":2,"paused":PAUSED}}
        """.Replace("NAME", name).Replace("PAUSED", paused ? "true" : "false")), "Deployment", "apps/v1");

    [Fact]
    public void For_ActionsThatApplyToAll_AndNeedNoInput()
    {
        var ids = BulkActions.For(Deployments, [Deployment("a"), Deployment("b")]).Select(a => a.Id).ToList();

        Assert.Contains("restart", ids);
        Assert.Contains("delete", ids);
        Assert.Contains("pause", ids);
        Assert.DoesNotContain("scale", ids);    // needs a replica count
        Assert.DoesNotContain("rollback", ids); // one at a time
    }

    [Fact]
    public void For_MixedStates_OnlyWhatSuitsEvery()
    {
        var ids = BulkActions.For(Deployments, [Deployment("a"), Deployment("b", paused: true)]).Select(a => a.Id).ToList();

        Assert.DoesNotContain("pause", ids);  // b is already paused
        Assert.DoesNotContain("resume", ids); // a isn't
        Assert.Contains("restart", ids);
    }

    [Fact]
    public async Task Run_EachObject_ReportingFailuresWithoutStopping()
    {
        var deleted = new List<string>();
        var api = new FakeKubeApi
        {
            OnDelete = request =>
            {
                if (request.Path.Contains("/deployments/b"))
                {
                    throw new KubeApiException(HttpStatusCode.Forbidden, "deployments.apps \"b\" is forbidden");
                }

                deleted.Add(request.Path);
                return Json("{}");
            }
        };
        var progress = new List<(int, int)>();
        var delete = BulkActions.For(Deployments, [Deployment("a")]).Single(a => a.Id == "delete");

        var results = await BulkActions.RunAsync(delete, api, Deployments, [Deployment("a"), Deployment("b"), Deployment("c")], dryRun: false,
            new SyncProgress(progress));

        Assert.Equal([true, false, true], results.Select(r => r.Result.Success));
        Assert.Equal(2, deleted.Count);
        Assert.Equal([(1, 3), (2, 3), (3, 3)], progress);
        Assert.Equal("Delete: 2 of 3 succeeded, 1 failed", BulkActions.Summary(delete, results, dryRun: false));
    }

    private sealed class SyncProgress(List<(int, int)> seen) : IProgress<(int Done, int Total)>
    {
        public void Report((int Done, int Total) value) => seen.Add(value);
    }
}
