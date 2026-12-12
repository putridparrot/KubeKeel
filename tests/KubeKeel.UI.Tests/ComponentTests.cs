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

public class InsightRuleDialogTests : UiTest
{
    // Save writes to the real ~/.kubekeel/insights, so these stop short of it: drafts aren't written until then

    private static readonly ResourceType Deployments = new() { Group = "apps", Version = "v1", Kind = "Deployment", Plural = "deployments", Namespaced = true, Verbs = ["get", "list"] };

    public InsightRuleDialogTests()
    {
        Services.AddSingleton<ThemeState>(); // the YAML editor's
        Services.AddSingleton<IApiDiscovery>(new FixedDiscovery(new DiscoveryResult([Deployments], [])));
        Services.AddSingleton(new KubeKeel.Metrics.PrometheusMetrics(_ => Api, _ => null)); // looked for only by rules on use over time
        UseCluster();

        // one Deployment whose container has no memory limit; every other kind lists empty
        Api.OnGet = path => RecordingApi.Json(path.StartsWith("/apis/apps/v1/deployments", StringComparison.Ordinal)
            ? """
              {"items":[{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"shop"},
                "spec":{"template":{"spec":{"containers":[{"name":"api","image":"a:1"}]}}}}]}
              """
            : """{"items":[]}""");
    }

    private sealed class FixedDiscovery(DiscoveryResult result) : IApiDiscovery
    {
        public Task<DiscoveryResult> GetAsync(string contextName, bool refresh = false, CancellationToken cancellationToken = default) => Task.FromResult(result);
        public event EventHandler<string>? Refreshed { add { } remove { } }
    }

    private IRenderedComponent<InsightRuleDialog> Dialog(string ruleId) =>
        Render<InsightRuleDialog>(p => p.Add(d => d.Rule, InsightRules.Load(null).Rules.Single(r => r.Id == ruleId)));

    private static void Click(IRenderedComponent<InsightRuleDialog> cut, string text) =>
        cut.FindAll("fluent-button").First(b => b.TextContent.Trim() == text).Click();

    [Fact]
    public void ABuiltIn_IsShownReadOnly_ThenCopiedUnderANewId_AsADraft()
    {
        var cut = Dialog("no-memory-limit");
        Assert.Contains("built-in (read-only)", cut.Markup);
        Assert.Empty(cut.FindAll("fluent-checkbox"));

        Click(cut, "Make a copy");

        Assert.Contains("not saved yet", cut.Markup);
        Assert.Contains("✓ 1 rule", cut.Find(".rule-check").TextContent);
        Assert.Contains("Turn off the built-in", cut.Find("fluent-checkbox").OuterHtml);
        Assert.Contains("Save", cut.FindAll("fluent-button").Select(b => b.TextContent.Trim()));
    }

    [Fact]
    public void AnOverride_KeepsTheId_AndSaysItReplacesTheBuiltIn()
    {
        var cut = Dialog("no-memory-limit");

        Click(cut, "Override…");

        Assert.Contains("replaces", cut.Find(".rule-hint").TextContent);
        Assert.Contains("replacing the built-in no-memory-limit", cut.Find(".rule-check").TextContent);
    }

    [Fact]
    public void ARuleCheckedInCode_SaysTheCopyCantChangeWhatItLooksFor()
    {
        var analyzed = InsightRules.Load(null).Rules.First(r => r.Analyzer is not null);
        var cut = Render<InsightRuleDialog>(p => p.Add(d => d.Rule, analyzed));

        Assert.Contains($"analyzer: {analyzed.Analyzer}", cut.Markup);
    }

    [Fact]
    public void Test_RunsTheRuleOverTheClusterNow_ListingOnly()
    {
        var cut = Dialog("no-memory-limit");

        Click(cut, "Test");

        cut.WaitForAssertion(() => Assert.Contains("1 finding", cut.Find(".rule-test-head").TextContent));
        Assert.Contains("test, all namespaces", cut.Find(".rule-test-head").TextContent);
        var finding = cut.Find(".rule-test-list li").TextContent;
        Assert.Contains("shop/web", finding);
        Assert.Contains("(api)", finding);
        Assert.Contains("Pod: not served by this cluster", cut.Find(".rule-test-hint").TextContent); // the kinds it couldn't check, said
        Assert.Empty(Api.Patches);
    }

    [Fact]
    public void Test_UsesTheDraftAsEdited_NotTheSavedRule()
    {
        var cut = Dialog("no-memory-limit");
        Click(cut, "Make a copy");
        JSInterop.Setup<string>(call => call.Identifier.EndsWith("getValue", StringComparison.OrdinalIgnoreCase)).SetResult("id: broken\n"); // as if typed into Monaco

        Click(cut, "Test");

        cut.WaitForAssertion(() => Assert.Contains("Fix the rule first", cut.Markup));
        Assert.Empty(Api.Gets); // nothing listed for a rule that doesn't read
    }
}

public class OomDiagnosisDialogTests : UiTest
{
    private const string PodJson = """
        {"apiVersion":"v1","kind":"Pod","metadata":{"name":"web-1","namespace":"shop","ownerReferences":[{"kind":"ReplicaSet","name":"web-abc","uid":"rs-1","controller":true}]},
         "spec":{"nodeName":"node-1","containers":[{"name":"app","image":"eclipse-temurin:21-jre","env":[{"name":"JAVA_OPTS","value":"-Xmx1g"}],"resources":{"limits":{"memory":"1Gi"}}}]},
         "status":{"containerStatuses":[{"name":"app","restartCount":2,"lastState":{"terminated":{"reason":"OOMKilled"}}}]}}
        """;

    private static readonly ResourceType[] Types =
    [
        new() { Group = "", Version = "v1", Kind = "Pod", Plural = "pods", Namespaced = true, Verbs = ["get", "list"] },
        new() { Group = "apps", Version = "v1", Kind = "ReplicaSet", Plural = "replicasets", Namespaced = true, Verbs = ["get", "list"] },
        new() { Group = "apps", Version = "v1", Kind = "Deployment", Plural = "deployments", Namespaced = true, Verbs = ["get", "list", "patch"] },
    ];

    // the cluster's Prometheus, as if set in Settings; null: none (looking for one finds nothing here)
    private string? _prometheus;

    public OomDiagnosisDialogTests()
    {
        Services.AddSingleton<IApiDiscovery>(new FixedDiscovery(new DiscoveryResult(Types, [])));
        Services.AddSingleton(new KubeKeel.Metrics.PrometheusMetrics(_ => Api, _ => _prometheus));
        UseCluster();
        Api.OnGet = path => path switch
        {
            _ when path.StartsWith("/api/v1/namespaces/shop/pods/web-1", StringComparison.Ordinal) => RecordingApi.Json(PodJson),
            _ when path.StartsWith("/api/v1/namespaces/shop/pods?", StringComparison.Ordinal) => RecordingApi.Json($"{{\"items\":[{PodJson},{PodJson.Replace("\"web-1\"", "\"web-2\"")}]}}"), // both replicas killed
            _ when path.Contains("/events", StringComparison.Ordinal) => RecordingApi.Json("""{"items":[]}"""),
            _ when path.StartsWith("/apis/apps/v1/namespaces/shop/replicasets/web-abc", StringComparison.Ordinal) => RecordingApi.Json(
                """{"apiVersion":"apps/v1","kind":"ReplicaSet","metadata":{"name":"web-abc","namespace":"shop","ownerReferences":[{"kind":"Deployment","name":"web","controller":true}]}}"""),
            _ when path.StartsWith("/apis/apps/v1/namespaces/shop/deployments/web", StringComparison.Ordinal) => RecordingApi.Json(
                """{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"shop"},"spec":{"template":{"spec":{"containers":[{"name":"app","image":"eclipse-temurin:21-jre"}]}}}}"""),
            _ => throw new KubeApiException(System.Net.HttpStatusCode.Forbidden, $"no {path}")
        };
    }

    private sealed class FixedDiscovery(DiscoveryResult result) : IApiDiscovery
    {
        public Task<DiscoveryResult> GetAsync(string contextName, bool refresh = false, CancellationToken cancellationToken = default) => Task.FromResult(result);
        public event EventHandler<string>? Refreshed { add { } remove { } }
    }

    [Fact]
    public void TheLikelyCause_IsShownWithItsEvidence_AndTheLimitFixGoesToTheDeployment()
    {
        var pod = new KubeObject(JsonDocument.Parse(PodJson).RootElement.Clone());
        var cut = Render<OomDiagnosisDialog>(p => p.Add(d => d.Pod, pod).Add(d => d.Container, "app").Add(d => d.ContextName, "test"));

        cut.WaitForAssertion(() => Assert.Contains("Java's heap may grow as big as the limit", cut.Markup));
        var first = cut.Find(".dx-cause");
        Assert.Contains("likely", first.ClassName);
        Assert.Contains("-Xmx1g", first.TextContent);
        Assert.Contains("every replica (2)", cut.Markup);
        Assert.Contains("no permission to read its node", cut.Find(".dx-gaps").TextContent); // what it couldn't check, said
        Assert.EndsWith("?select=shop%2Fweb-1&tab=diagnostics", cut.FindAll(".dx-actions a").First(a => a.TextContent.Contains("heap dump")).GetAttribute("href"));

        cut.FindAll("fluent-button").First(b => b.TextContent.Trim() == "Raise the limit…").Click();

        var fix = cut.Find(".fix-dialog"); // the usual fix dialog, for the Deployment's pod template
        Assert.Contains("Deployment", fix.TextContent);
        Assert.Contains("1536Mi", fix.InnerHtml); // the suggested limit: half as much again
        Assert.Empty(Api.Patches); // nothing changed until it's applied there
    }

    [Fact]
    public void WithPrometheus_ItsHistorySaysTheLimitIsTooLow_AndTheFixIsSizedFromIt()
    {
        _prometheus = "monitoring/prometheus:9090";

        // three runs between kills, a scrape every 15s: up to 950Mi in a couple of minutes, then flat, near the 1Gi limit
        var start = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds();
        string Points(Func<int, int, double> value) => string.Join(",",
            Enumerable.Range(0, 3).SelectMany(run => Enumerable.Range(0, 30).Select(i => (Time: start + (run * 30 + i) * 15, Value: value(run, i))))
                .Select(p => $"[{p.Time},\"{p.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}\"]"));
        var memory = Points((_, i) => Math.Min(950, 200 + i * 100) * 1024d * 1024);
        var restarts = Points((run, _) => run);
        string Range(string values) => """{"status":"success","data":{"result":[{"metric":{"pod":"web-1"},"values":[""" + values + "]}]}}";

        var cluster = Api.OnGet;
        Api.OnGet = path => !path.Contains("/proxy/api/v1/query_range", StringComparison.Ordinal) ? cluster(path)
            : path.Contains("restarts_total", StringComparison.Ordinal) ? RecordingApi.Json(Range(restarts))
            : path.Contains("container%3D%22app%22", StringComparison.Ordinal) ? RecordingApi.Json(Range(memory))
            : RecordingApi.Json("""{"status":"success","data":{"result":[]}}""");

        var pod = new KubeObject(JsonDocument.Parse(PodJson).RootElement.Clone());
        var cut = Render<OomDiagnosisDialog>(p => p.Add(d => d.Pod, pod).Add(d => d.Container, "app").Add(d => d.ContextName, "test"));

        cut.WaitForAssertion(() => Assert.Contains("Its limit is too low for its work", cut.Markup));
        Assert.DoesNotContain("or it leaks", cut.Markup); // the guess from now gives way to what the history shows
        Assert.Contains("Memory, last", cut.Find(".oom-history figure").TextContent); // the chart, with the limit on it
        Assert.Contains("Limit", cut.Find(".oom-history figure").TextContent);

        cut.FindAll("fluent-button").First(b => b.TextContent.Trim() == "Raise the limit…").Click();
        Assert.Contains("1280Mi", cut.Find(".fix-dialog").InnerHtml); // a quarter above what it was killed at, not half as much again
        Assert.Empty(Api.Patches);
    }
}

public class CrashDiagnosisDialogTests : UiTest
{
    private static readonly string Now = DateTimeOffset.UtcNow.ToString("O");
    private static readonly string Earlier = DateTimeOffset.UtcNow.AddMinutes(-30).ToString("O");

    private static readonly string PodJson =
        "{\"apiVersion\":\"v1\",\"kind\":\"Pod\",\"metadata\":{\"name\":\"web-abc-x1\",\"namespace\":\"shop\",\"ownerReferences\":[{\"kind\":\"ReplicaSet\",\"name\":\"web-abc\",\"uid\":\"rs-2\",\"controller\":true}]}," +
        "\"spec\":{\"containers\":[{\"name\":\"app\",\"image\":\"shop/web:2\"}]}," +
        "\"status\":{\"containerStatuses\":[{\"name\":\"app\",\"restartCount\":6,\"state\":{\"waiting\":{\"reason\":\"CrashLoopBackOff\"}}," +
        "\"lastState\":{\"terminated\":{\"exitCode\":1,\"reason\":\"Error\",\"startedAt\":\"" + Now + "\",\"finishedAt\":\"" + Now + "\"}}}]}}";

    private static readonly ResourceType[] Types =
    [
        new() { Group = "", Version = "v1", Kind = "Pod", Plural = "pods", Namespaced = true, Verbs = ["get", "list"] },
        new() { Group = "apps", Version = "v1", Kind = "ReplicaSet", Plural = "replicasets", Namespaced = true, Verbs = ["get", "list"] },
        new() { Group = "apps", Version = "v1", Kind = "Deployment", Plural = "deployments", Namespaced = true, Verbs = ["get", "list", "patch"] },
    ];

    private sealed class FixedDiscovery(DiscoveryResult result) : IApiDiscovery
    {
        public Task<DiscoveryResult> GetAsync(string contextName, bool refresh = false, CancellationToken cancellationToken = default) => Task.FromResult(result);
        public event EventHandler<string>? Refreshed { add { } remove { } }
    }

    public CrashDiagnosisDialogTests()
    {
        Services.AddSingleton<IApiDiscovery>(new FixedDiscovery(new DiscoveryResult(Types, [])));
        UseCluster();

        var rs2 = "{\"apiVersion\":\"apps/v1\",\"kind\":\"ReplicaSet\",\"metadata\":{\"name\":\"web-abc\",\"namespace\":\"shop\",\"uid\":\"rs-2\",\"creationTimestamp\":\"" + Earlier + "\"," +
                  "\"annotations\":{\"deployment.kubernetes.io/revision\":\"2\"},\"ownerReferences\":[{\"kind\":\"Deployment\",\"name\":\"web\",\"uid\":\"d-1\",\"controller\":true}]}," +
                  "\"spec\":{\"template\":{\"spec\":{\"containers\":[{\"name\":\"app\",\"image\":\"shop/web:2\"}]}}}}";
        var rs1 = "{\"apiVersion\":\"apps/v1\",\"kind\":\"ReplicaSet\",\"metadata\":{\"name\":\"web-old\",\"namespace\":\"shop\",\"uid\":\"rs-1\"," +
                  "\"annotations\":{\"deployment.kubernetes.io/revision\":\"1\"},\"ownerReferences\":[{\"kind\":\"Deployment\",\"name\":\"web\",\"uid\":\"d-1\",\"controller\":true}]}," +
                  "\"spec\":{\"template\":{\"spec\":{\"containers\":[{\"name\":\"app\",\"image\":\"shop/web:1\"}]}}},\"status\":{\"readyReplicas\":2}}";
        Api.OnGet = path => path switch
        {
            _ when path.StartsWith("/api/v1/namespaces/shop/pods/web-abc-x1", StringComparison.Ordinal) => RecordingApi.Json(PodJson),
            _ when path.Contains("/events", StringComparison.Ordinal) => RecordingApi.Json("""{"items":[]}"""),
            _ when path.StartsWith("/apis/apps/v1/namespaces/shop/replicasets/web-abc", StringComparison.Ordinal) => RecordingApi.Json(rs2),
            _ when path.StartsWith("/apis/apps/v1/namespaces/shop/replicasets?", StringComparison.Ordinal) => RecordingApi.Json($"{{\"items\":[{rs1},{rs2}]}}"),
            _ when path.StartsWith("/apis/apps/v1/namespaces/shop/deployments/web", StringComparison.Ordinal) => RecordingApi.Json(
                """{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"shop","uid":"d-1","annotations":{"deployment.kubernetes.io/revision":"2"}}}"""),
            _ => throw new KubeApiException(System.Net.HttpStatusCode.Forbidden, $"no {path}")
        };

        // its previous run's log
        Api.OnStream = path => path.Contains("previous=true", StringComparison.Ordinal)
            ? ["starting web 2.0", "connecting to the database", "dial tcp 10.96.14.2:5432: connect: connection refused", "exiting"]
            : [];
    }

    [Fact]
    public void ItsLastLogLines_AndTheLatestRollout_SayWhy_AndARollbackIsOffered()
    {
        var pod = new KubeObject(JsonDocument.Parse(PodJson).RootElement.Clone());
        var cut = Render<CrashDiagnosisDialog>(p => p.Add(d => d.Pod, pod).Add(d => d.Container, "app").Add(d => d.ContextName, "test"));

        cut.WaitForAssertion(() => Assert.Contains("It can't connect to 10.96.14.2:5432", cut.Markup));
        Assert.Contains("It broke with the latest rollout (revision 2)", cut.Markup);
        Assert.Contains("the image changed: shop/web:1 → shop/web:2", cut.Markup);
        Assert.Contains("connection refused", Assert.Single(cut.FindAll(".crash-hit")).TextContent); // the line it came from, marked in the log

        cut.FindAll("fluent-button").First(b => b.TextContent.Trim() == "Roll back…").Click();

        Assert.Contains("Roll back deployment web", cut.Markup); // the usual rollback action, confirmed there
        Assert.Empty(Api.Patches);
    }
}

public class PendingDiagnosisDialogTests : UiTest
{
    private const string PodJson = """
        {"apiVersion":"v1","kind":"Pod","metadata":{"name":"web-1","namespace":"shop"},
         "spec":{"containers":[{"name":"app","image":"a:1","resources":{"requests":{"memory":"2Gi"}}}]},
         "status":{"phase":"Pending","conditions":[{"type":"PodScheduled","status":"False","reason":"Unschedulable",
           "message":"0/1 nodes are available: 1 Insufficient memory. preemption: 0/1 nodes are available: 1 No preemption victims found for incoming pod."}]}}
        """;

    private sealed class FixedDiscovery(DiscoveryResult result) : IApiDiscovery
    {
        public Task<DiscoveryResult> GetAsync(string contextName, bool refresh = false, CancellationToken cancellationToken = default) => Task.FromResult(result);
        public event EventHandler<string>? Refreshed { add { } remove { } }
    }

    [Fact]
    public void NotEnoughMemory_IsCheckedAgainstTheNodes()
    {
        Services.AddSingleton<IApiDiscovery>(new FixedDiscovery(new DiscoveryResult([], [])));
        UseCluster();
        Api.OnGet = path => path switch
        {
            _ when path.StartsWith("/api/v1/namespaces/shop/pods/web-1", StringComparison.Ordinal) => RecordingApi.Json(PodJson),
            _ when path.Contains("/events", StringComparison.Ordinal) => RecordingApi.Json("""{"items":[]}"""),
            _ when path.StartsWith("/api/v1/nodes", StringComparison.Ordinal) => RecordingApi.Json(
                """{"items":[{"metadata":{"name":"docker-desktop"},"spec":{},"status":{"allocatable":{"cpu":"4","memory":"4Gi"}}}]}"""),
            _ when path.StartsWith("/api/v1/pods?", StringComparison.Ordinal) => RecordingApi.Json(
                """{"items":[{"metadata":{"name":"big"},"spec":{"nodeName":"docker-desktop","containers":[{"name":"c","resources":{"requests":{"memory":"3Gi"}}}]},"status":{"phase":"Running"}}]}"""),
            _ => throw new KubeApiException(System.Net.HttpStatusCode.Forbidden, $"no {path}")
        };

        var pod = new KubeObject(JsonDocument.Parse(PodJson).RootElement.Clone());
        var cut = Render<PendingDiagnosisDialog>(p => p.Add(d => d.Pod, pod).Add(d => d.ContextName, "test"));

        cut.WaitForAssertion(() => Assert.Contains("Not enough memory free on any node", cut.Markup));
        Assert.Contains("not scheduled to a node", cut.Find(".dx-meta").TextContent);
        Assert.Contains("the most free on any node: 1Gi on docker-desktop", cut.Markup);
        Assert.Empty(Api.Patches);
    }
}

public class SettingsPageTests : UiTest
{
    public SettingsPageTests()
    {
        Services.AddSingleton<ITerminalLauncher, NoTerminals>();
        Services.AddSingleton(new KubeKeel.Metrics.PrometheusMetrics(_ => Api, _ => null));
        UseCluster();
    }

    private IRenderedComponent<SettingsPage> Insights()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/settings?section=insights");
        return Render<SettingsPage>();
    }

    [Fact]
    public void EfficiencyThresholds_AreSaved_KeptInRange_AndReset()
    {
        var page = Insights();

        page.Find("#kp-efficiency-history").Change("14");
        Assert.Equal(14, Settings.Current.EfficiencyInEffect.HistoryDays);

        page.Find("#kp-efficiency-throttled").Change("500"); // over 100%
        Assert.Equal(100, Settings.Current.EfficiencyInEffect.ThrottledPercent);

        page.Find("#kp-efficiency-history").Change("not a number"); // ignored
        Assert.Equal(14, Settings.Current.EfficiencyInEffect.HistoryDays);

        page.FindAll("fluent-button").Single(b => b.TextContent.Contains("Reset to defaults")).Click();
        Assert.Equal(new KubeKeel.Insights.EfficiencyThresholds(), Settings.Current.EfficiencyInEffect);
    }

    private sealed class NoTerminals : ITerminalLauncher
    {
        public IReadOnlyList<(string Value, string Label)> Choices => [("auto", "Automatic")];

        public void Open(IReadOnlyDictionary<string, string> environment, string title, string banner, string terminal = "auto",
            string? customCommand = null, string? run = null)
        {
        }
    }
}

public class QuotaViewTests : UiTest
{
    private static KubeObject Obj(string json) => new(JsonDocument.Parse(json).RootElement.Clone(), apiVersion: "v1");

    [Fact]
    public void AQuota_ShowsUseAgainstEachLimit_FlaggingTheFullOnes()
    {
        var view = Render<QuotaView>(p => p.Add(v => v.Item, Obj("""
            {"apiVersion":"v1","kind":"ResourceQuota","metadata":{"name":"team","namespace":"shop"},
             "spec":{"hard":{"pods":"10","requests.cpu":"4"},"scopes":["NotBestEffort"]},
             "status":{"hard":{"pods":"10","requests.cpu":"4"},"used":{"pods":"10","requests.cpu":"1"}}}
            """)));

        var rows = view.FindAll("table.quota-usage tbody tr");
        Assert.Equal(2, rows.Count);
        Assert.Contains("quota-full", rows[0].ClassName);
        Assert.Contains("100%", rows[0].TextContent);
        Assert.Contains("25%", rows[1].TextContent);
        Assert.Contains("Used up", view.Markup);
        Assert.Contains("Pods with requests or limits", view.Find("ul.quota-scopes").TextContent);
    }

    [Fact]
    public void ALimitRange_ShowsItsDefaultsAndBounds()
    {
        var view = Render<QuotaView>(p => p.Add(v => v.Item, Obj("""
            {"apiVersion":"v1","kind":"LimitRange","metadata":{"name":"defaults","namespace":"shop"},
             "spec":{"limits":[{"type":"Container","defaultRequest":{"cpu":"100m"},"default":{"cpu":"500m"}}]}}
            """)));

        var cells = view.FindAll("table.quota-limits tbody td").Select(c => c.TextContent).ToList();
        Assert.Equal(["Container", "cpu", "100m", "500m", "—", "—", "—"], cells);
    }
}
