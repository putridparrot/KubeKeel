using System.Net;
using KubePilot.Actions;
using KubePilot.Api;
using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class PermissionsTests
{
    private static readonly ResourceType Deployments = new()
    {
        Group = "apps", Version = "v1", Kind = "Deployment", Plural = "deployments", Namespaced = true, Verbs = ["list", "patch", "delete"]
    };

    private static readonly KubeObject Web = new(Json("""{"metadata":{"name":"web","namespace":"shop"}}"""), "Deployment", "apps/v1");

    [Fact]
    public void Actions_DeclareWhatTheyNeed()
    {
        Assert.Equal("patch deployments.apps/scale", new ScaleAction().Requires(Deployments, Web).Single().Label);
        Assert.Equal("delete deployments.apps", new DeleteAction().Requires(Deployments, Web).Single().Label);
        Assert.Equal("patch deployments.apps", new RolloutRestartAction().Requires(Deployments, Web).Single().Label);
        Assert.Equal("kubectl auth can-i patch deployments.apps/scale web -n shop", new ScaleAction().Requires(Deployments, Web).Single().Kubectl);
    }

    [Fact]
    public async Task Check_AsksTheServer_AndReportsTheDeniedPermission()
    {
        var bodies = new List<string>();
        var api = new FakeKubeApi
        {
            OnPost = request =>
            {
                bodies.Add(request.Body!);
                return Json(request.Body!.Contains("\"verb\":\"delete\"") ? """{"status":{"allowed":false}}""" : """{"status":{"allowed":true}}""");
            }
        };
        var checker = new PermissionChecker();

        var patch = await checker.CheckAsync("dev", api, new RolloutRestartAction().Requires(Deployments, Web));
        var delete = await checker.CheckAsync("dev", api, new DeleteAction().Requires(Deployments, Web));

        Assert.True(patch.Allowed);
        Assert.Equal((false, "delete deployments.apps"), (delete.Allowed, delete.Denied!.Label));
        Assert.Contains("\"kind\":\"SelfSubjectAccessReview\"", bodies[0]);
        Assert.Contains("\"namespace\":\"shop\"", bodies[0]);
    }

    [Fact]
    public async Task Check_IsCached_AndAFailedReviewDoesNotBlock()
    {
        var calls = 0;
        var api = new FakeKubeApi { OnPost = _ => { calls++; throw new KubeApiException(HttpStatusCode.NotFound, "no such API"); } };
        var checker = new PermissionChecker();
        var needed = new ScaleAction().Requires(Deployments, Web);

        var first = await checker.CheckAsync("dev", api, needed);
        var second = await checker.CheckAsync("dev", api, needed);

        Assert.Null(first.Allowed); // unknown: the UI doesn't disable anything
        Assert.Null(second.Allowed);
        Assert.Equal(1, calls);
    }
}
