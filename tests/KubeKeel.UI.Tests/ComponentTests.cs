using System.Text.Json;
using Bunit;
using KubeKeel.Api;
using KubeKeel.Components.Details;
using KubeKeel.Components.Layout;
using KubeKeel.Components.Pages;
using KubeKeel.Editing;
using KubeKeel.Insights;
using KubeKeel.Resources;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using KubeKeel.Services;

namespace KubeKeel.UI.Tests;

public class TemplateValuesDialogTests : UiTest
{
    [Fact]
    public void AFieldPerValue_StartingAtItsDefault_AndInsertGivesTheValues()
    {
        IReadOnlyDictionary<string, string>? done = null;
        var cut = Render<TemplateValuesDialog>(p => p
            .Add(d => d.Parameters, [new TemplateParameter("name", "my-app", "The app's name"), new TemplateParameter("image", "nginx:1.27", null)])
            .Add(d => d.OnDone, values => done = values));

        Assert.Equal(2, cut.FindAll("fluent-text-field").Count);
        Assert.Contains("The app's name", cut.Markup);

        cut.FindAll("fluent-button").First(b => b.TextContent.Trim() == "Insert").Click();

        Assert.Equal("my-app", done!["name"]);
        Assert.Equal("nginx:1.27", done["image"]);
    }

    [Fact]
    public void AValueWithNoDefault_MustBeFilledIn()
    {
        var cut = Render<TemplateValuesDialog>(p => p.Add(d => d.Parameters, [new TemplateParameter("tag", null, null)]));

        Assert.True(cut.FindAll("fluent-button").First(b => b.TextContent.Trim() == "Insert").HasAttribute("disabled"));
    }
}

public class InsightFixDialogTests : UiTest
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private const string DeploymentJson = """
        {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"shop"},
         "spec":{"replicas":3,"selector":{"matchLabels":{"app":"web"}},"template":{"metadata":{"labels":{"app":"web"}},"spec":{"containers":[{"name":"api","image":"a:1"}]}}}}
        """;

    private static readonly ResourceType Deployments = new() { Group = "apps", Version = "v1", Kind = "Deployment", Plural = "deployments", Namespaced = true, Verbs = ["get", "patch"] };

    private static InsightFinding Finding(string ruleId)
    {
        var deployment = new KubeObject(JsonDocument.Parse(DeploymentJson).RootElement.Clone());
        var rule = InsightRules.Load(null).Rules.Single(r => r.Id == ruleId);
        return InsightEngine.Evaluate([rule], new InsightInput([deployment], Now)).First();
    }

    private IRenderedComponent<InsightFixDialog> Dialog(InsightFinding finding, Action<bool>? onClose = null)
    {
        Api.OnGet = _ => RecordingApi.Json(DeploymentJson);
        UseCluster();
        return Render<InsightFixDialog>(p => p
            .Add(d => d.Findings, [finding])
            .Add(d => d.Types, new Dictionary<string, ResourceType> { ["Deployment"] = Deployments })
            .Add(d => d.ContextName, "test")
            .Add(d => d.OnClose, changed => onClose?.Invoke(changed)));
    }

    private static void Click(IRenderedComponent<InsightFixDialog> cut, string text) =>
        cut.FindAll("fluent-button").First(b => b.TextContent.Trim() == text).Click();

    [Fact]
    public void ThePatch_IsPreviewed_DryRun_ThenApplied_AndUndone()
    {
        var closedWithChanges = false;
        var cut = Dialog(Finding("privilege-escalation"), changed => closedWithChanges = changed);

        Assert.Contains("allowPrivilegeEscalation: false", cut.Find(".fix-preview").TextContent);

        Click(cut, "Dry run");
        cut.WaitForAssertion(() => Assert.Contains("nothing was changed", cut.Markup));
        Assert.EndsWith("?dryRun=All", Assert.Single(Api.Patches).Path);

        Click(cut, "Apply fix");
        cut.WaitForAssertion(() => Assert.Contains("Undo", cut.Markup));
        Assert.Equal(2, Api.Patches.Count);
        Assert.Equal("patch deployments shop/web", Assert.Single(Log.Entries).What); // through the change log, as in the app

        Click(cut, "Undo");
        cut.WaitForAssertion(() => Assert.Contains("Undone", cut.Markup));
        var undo = Api.Patches.Last();
        Assert.Contains("\"securityContext\":null", undo.Body); // it had none: removed again

        Click(cut, "Done");
        Assert.True(closedWithChanges);
    }

    [Fact]
    public void ACreateFix_OpensApplyYaml_WithTheObject()
    {
        var finding = InsightEngine.Evaluate([InsightRules.Load(null).Rules.Single(r => r.Id == "no-disruption-budget")],
            new InsightInput([new KubeObject(JsonDocument.Parse(DeploymentJson).RootElement.Clone())], Now)).Single();
        var cut = Dialog(finding);

        Click(cut, "Open in Apply YAML");

        var draft = Services.GetService(typeof(ApplyYamlDraft)) as ApplyYamlDraft;
        Assert.Contains("kind: PodDisruptionBudget", draft!.Take()!.Value.Yaml);
        Assert.EndsWith("/apply", Services.GetService(typeof(NavigationManager)) is NavigationManager n ? n.Uri : "");
        Assert.Empty(Api.Patches); // nothing changed until it's applied there
    }

    [Fact]
    public void AProtectedContext_RefusesTheFix_ButNotTheDryRun()
    {
        Settings.Update(s => s with { ProtectedContexts = ["test"] });
        var cut = Dialog(Finding("privilege-escalation"));

        Click(cut, "Dry run");
        cut.WaitForAssertion(() => Assert.Contains("nothing was changed", cut.Markup));

        Click(cut, "Apply fix");
        cut.WaitForAssertion(() => Assert.Contains("is protected", cut.Markup));
        Assert.Single(Api.Patches); // the dry run only
        Assert.Empty(Log.Entries);
    }
}

public class ProtectedBadgeTests : UiTest
{
    [Fact]
    public void NothingForAnOrdinaryContext()
    {
        var cut = Render<ProtectedBadge>(p => p.Add(b => b.ContextName, "dev"));

        Assert.Empty(cut.FindAll("button"));
    }

    [Fact]
    public void AProtectedContext_ShowsLocked_AndUnlocksForAWhile()
    {
        Settings.Update(s => s with { ProtectedContexts = ["prod"] });
        var cut = Render<ProtectedBadge>(p => p.Add(b => b.ContextName, "prod"));

        Assert.Contains("Protected", cut.Find("button").TextContent);

        cut.Find("button").Click();
        Assert.Contains("Changes allowed", cut.Find("button").TextContent);
        Assert.True(Guard.IsAllowed("prod"));

        cut.Find("button").Click();
        Assert.False(Guard.IsAllowed("prod"));
    }
}

public class InsightStripTests : UiTest
{
    [Fact]
    public void ADeploymentsInsights_AreListed_WithFixes()
    {
        UseCluster();
        var deployment = new KubeObject(JsonDocument.Parse("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"shop"},
             "spec":{"replicas":1,"template":{"spec":{"containers":[{"name":"api","image":"a:latest"}]}}}}
            """).RootElement.Clone());
        var discovery = new DiscoveryResult([new ResourceType { Group = "apps", Version = "v1", Kind = "Deployment", Plural = "deployments", Namespaced = true, Verbs = ["get", "list", "patch"] }], []);

        var cut = Render<InsightStrip>(p => p.Add(s => s.Item, deployment).Add(s => s.ContextName, "test").Add(s => s.Discovery, discovery));

        Assert.Contains("insights:", cut.Find(".is-head").TextContent);
        cut.Find(".is-head").Click();
        Assert.Contains(cut.FindAll(".is-list li"), li => li.TextContent.Contains("Image not pinned"));
        Assert.NotEmpty(cut.FindAll(".is-fix"));
    }

    [Fact]
    public void APod_IsToldToFixItsController()
    {
        UseCluster();
        var pod = new KubeObject(JsonDocument.Parse("""
            {"apiVersion":"v1","kind":"Pod","metadata":{"name":"web-1","namespace":"shop","ownerReferences":[{"kind":"ReplicaSet","name":"web-abc","controller":true}]},
             "spec":{"containers":[{"name":"api","image":"a:1"}]}}
            """).RootElement.Clone());

        var cut = Render<InsightStrip>(p => p.Add(s => s.Item, pod).Add(s => s.ContextName, "test"));
        cut.Find(".is-head").Click();

        Assert.Empty(cut.FindAll(".is-fix"));
        Assert.Contains("fix its Deployment", cut.Find(".is-note").TextContent);
        Assert.EndsWith("/insights?q=web", cut.Find(".is-more").GetAttribute("href")); // the Deployment's name, not the pod's
    }
}

public class ChangesPageTests : UiTest
{
    [Fact]
    public void AChange_CanBeUndone_FromTheLog()
    {
        UseCluster();
        var entry = Log.Record("test", "patch", "/apis/apps/v1/namespaces/shop/deployments/web", PatchTypes.MergePatch,
            """{"spec":{"replicas":5}}""", """{"kind":"Deployment","metadata":{"name":"web"},"spec":{"replicas":2}}""", """{"spec":{"replicas":2}}""");

        var cut = Render<ChangesPage>();
        Assert.Contains("patch deployments shop/web", cut.Markup);

        cut.FindAll(".ch-link").First(b => b.TextContent.Trim() == "Undo").Click();

        cut.WaitForAssertion(() => Assert.Contains("Undone: patch deployments shop/web", cut.Markup));
        Assert.Equal("""{"spec":{"replicas":2}}""", Api.Patches.Single().Body);
        Assert.NotNull(Log.Entries.Single(e => e.Id == entry.Id).UndoneAt);
    }
}
