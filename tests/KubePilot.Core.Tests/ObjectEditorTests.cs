using System.Net;
using KubePilot.Api;
using KubePilot.Editing;
using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class ObjectEditorTests
{
    private static readonly ResourceType Deployments = new()
    {
        Group = "apps", Version = "v1", Kind = "Deployment", Plural = "deployments", Namespaced = true, Verbs = ["get", "patch"]
    };

    // as it comes from a list: no kind/apiVersion in the JSON, managedFields present
    private static KubeObject Deployment(string resourceVersion = "100") => new(Json("""
        {"metadata":{"name":"web","namespace":"shop","resourceVersion":"RV","uid":"u1",
                     "creationTimestamp":"2025-01-01T00:00:00Z","managedFields":[{"manager":"kubectl"}],
                     "labels":{"app":"web"}},
         "spec":{"replicas":2,"template":{"spec":{"containers":[{"name":"web","image":"nginx:1.25"}]}}},
         "status":{"readyReplicas":2}}
        """.Replace("RV", resourceVersion)), "Deployment", "apps/v1");

    private static string Edit(KubeObject item, Func<string, string> change) => change(ObjectEditor.EditableYaml(item));

    [Fact]
    public void UnchangedYaml_HasNoChanges()
    {
        var item = Deployment();

        var plan = ObjectEditor.Plan(item, ObjectEditor.EditableYaml(item));

        Assert.Null(plan.Error);
        Assert.False(plan.HasChanges);
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void Change_IsAMinimalPatchGuardedByResourceVersion()
    {
        var item = Deployment();

        var plan = ObjectEditor.Plan(item, Edit(item, y => y.Replace("replicas: 2", "replicas: 5").Replace("nginx:1.25", "nginx:1.27")));

        Assert.True(plan.HasChanges);
        Assert.Equal(
        [
            "test /metadata/resourceVersion = \"100\"",
            "replace /spec/replicas = 5",
            "replace /spec/template/spec/containers/0/image = \"nginx:1.27\""
        ], plan.Operations.Select(o => o.ToString()));
    }

    [Fact]
    public void StatusAndReadOnlyEdits_AreDroppedWithWarnings()
    {
        var item = Deployment();

        var plan = ObjectEditor.Plan(item, Edit(item, y => y
            .Replace("readyReplicas: 2", "readyReplicas: 9")
            .Replace("uid: u1", "uid: other")
            .Replace("app: web", "app: shop")));

        Assert.Equal(["replace /metadata/labels/app = \"shop\""], plan.Changes.Select(o => o.ToString()));
        Assert.Equal(2, plan.Warnings.Count);
    }

    [Fact]
    public void OnlyIgnoredEdits_MeanNoChanges()
    {
        var item = Deployment();

        var plan = ObjectEditor.Plan(item, Edit(item, y => y.Replace("readyReplicas: 2", "readyReplicas: 9")));

        Assert.False(plan.HasChanges);
        Assert.Single(plan.Warnings);
    }

    [Theory]
    [InlineData("name: web", "name: web2", "metadata.name")]
    [InlineData("namespace: shop", "namespace: other", "metadata.namespace")]
    [InlineData("kind: Deployment", "kind: StatefulSet", "kind")]
    [InlineData("apiVersion: apps/v1", "apiVersion: apps/v2", "apiVersion")]
    public void IdentityChanges_AreRejected(string from, string to, string field)
    {
        var item = Deployment();

        var plan = ObjectEditor.Plan(item, Edit(item, y => y.Replace(from, to)));

        Assert.NotNull(plan.Error);
        Assert.Contains(field, plan.Error);
    }

    [Fact]
    public void InvalidYaml_IsAnError()
    {
        var plan = ObjectEditor.Plan(Deployment(), "spec: [oops");

        Assert.NotNull(plan.Error);
        Assert.False(plan.HasChanges);
    }

    [Fact]
    public void ManagedFieldsAreNotShown_SoTheirAbsenceIsNotARemoval()
    {
        var item = Deployment();

        Assert.DoesNotContain("managedFields", ObjectEditor.EditableYaml(item));
        Assert.False(ObjectEditor.Plan(item, ObjectEditor.EditableYaml(item)).HasChanges);
    }

    [Fact]
    public async Task Apply_SendsJsonPatchToTheObject()
    {
        var item = Deployment();
        var api = new FakeKubeApi
        {
            OnPatch = _ => Json("""{"metadata":{"name":"web","namespace":"shop","resourceVersion":"101"},"spec":{"replicas":5}}""")
        };
        var plan = ObjectEditor.Plan(item, Edit(item, y => y.Replace("replicas: 2", "replicas: 5")));

        var result = await ObjectEditor.ApplyAsync(api, Deployments, item, plan, dryRun: false);

        Assert.True(result.Success);
        Assert.Equal("101", result.Updated!.ResourceVersion);
        var patch = Assert.Single(api.Patches);
        Assert.Equal("/apis/apps/v1/namespaces/shop/deployments/web?fieldManager=kubepilot&fieldValidation=Strict", patch.Path);
        Assert.Equal(PatchTypes.JsonPatch, patch.ContentType);
        Assert.Equal("test", patch.BodyJson[0].GetProperty("op").GetString());
    }

    [Fact]
    public async Task Apply_DryRun_AddsTheQueryAndSaysSo()
    {
        var item = Deployment();
        var api = new FakeKubeApi { OnPatch = _ => Json("""{"metadata":{"name":"web"}}""") };
        var plan = ObjectEditor.Plan(item, Edit(item, y => y.Replace("replicas: 2", "replicas: 5")));

        var result = await ObjectEditor.ApplyAsync(api, Deployments, item, plan, dryRun: true);

        Assert.EndsWith("&dryRun=All", api.Patches.Single().Path);
        Assert.Contains("Dry run", result.Message);
    }

    [Fact]
    public async Task Apply_FailedResourceVersionTest_IsReportedAsAConflict()
    {
        var item = Deployment("100");
        var api = new FakeKubeApi
        {
            // what a real API server does when the test op fails: a generic 422 "Invalid"
            OnPatch = _ => throw new KubeApiException(HttpStatusCode.UnprocessableEntity, "the server rejected our request due to an error in our request", "Invalid"),
            OnGet = _ => Json("""{"metadata":{"name":"web","resourceVersion":"105"}}""")
        };
        var plan = ObjectEditor.Plan(item, Edit(item, y => y.Replace("replicas: 2", "replicas: 5")));

        var result = await ObjectEditor.ApplyAsync(api, Deployments, item, plan, dryRun: false);

        Assert.False(result.Success);
        Assert.True(result.Conflict);
        Assert.Equal("/apis/apps/v1/namespaces/shop/deployments/web", api.Gets.Single());
    }

    [Fact]
    public async Task Apply_ValidationError_IsReportedAsIs()
    {
        var item = Deployment("100");
        var api = new FakeKubeApi
        {
            OnPatch = _ => throw new KubeApiException(HttpStatusCode.UnprocessableEntity, "Deployment.apps \"web\" is invalid: spec.replicas: Invalid value: -1", "Invalid"),
            OnGet = _ => Json("""{"metadata":{"name":"web","resourceVersion":"100"}}""") // unchanged: not a conflict
        };
        var plan = ObjectEditor.Plan(item, Edit(item, y => y.Replace("replicas: 2", "replicas: -1")));

        var result = await ObjectEditor.ApplyAsync(api, Deployments, item, plan, dryRun: false);

        Assert.False(result.Conflict);
        Assert.Contains("spec.replicas", result.Message);
    }

    [Fact]
    public async Task Apply_WithoutChanges_DoesNotCallTheServer()
    {
        var item = Deployment();
        var api = new FakeKubeApi();

        var result = await ObjectEditor.ApplyAsync(api, Deployments, item, ObjectEditor.Plan(item, ObjectEditor.EditableYaml(item)), dryRun: false);

        Assert.True(result.Success);
        Assert.Empty(api.Patches);
    }
}
