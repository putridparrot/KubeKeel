using System.Text.Json;
using KubeKeel.Insights;
using KubeKeel.Resources;

namespace KubeKeel.Core.Tests;

public class InsightTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static KubeObject Obj(string json) => new(JsonDocument.Parse(json).RootElement.Clone());

    private static IReadOnlyList<InsightRule> BuiltIns => InsightRules.Load(null).Rules;

    private static InsightRule Rule(string id) => BuiltIns.Single(r => r.Id == id);

    private static IReadOnlyList<InsightFinding> Run(string ruleId, params KubeObject[] objects) =>
        InsightEngine.Evaluate([Rule(ruleId)], new InsightInput(objects, Now));

    private static KubeObject Deployment(string container, string podSecurity = "{}", int replicas = 2, string labels = """{"app":"web"}""") => Obj(
        """{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"shop"},"spec":{"replicas":""" + replicas +
        ""","template":{"metadata":{"labels":""" + labels + """},"spec":{"securityContext":""" + podSecurity +
        ""","containers":[""" + container + "]}}}}");

    [Fact]
    public void BuiltIns_Load_AreUnique_AndUseEveryAnalyzer()
    {
        var result = InsightRules.Load(null);

        Assert.Empty(result.Errors);
        Assert.True(result.Rules.Count >= 25);
        Assert.Equal(result.Rules.Count, result.Rules.Select(r => r.Id).Distinct().Count());
        Assert.Equal(InsightAnalyzers.Names.Order(), result.Rules.Where(r => r.Analyzer is not null).Select(r => r.Analyzer!).Order());
        Assert.All(result.Rules, r => Assert.False(string.IsNullOrWhiteSpace(r.Why), $"{r.Id} has no why"));
        Assert.All(result.Rules, r => Assert.False(string.IsNullOrWhiteSpace(r.Fix), $"{r.Id} has no fix"));
        Assert.Contains(result.Rules, r => r.Category == InsightCategory.Security);
    }

    [Fact]
    public void PodSpecRules_CheckTheTemplate_PerContainer_WithTheValuesTheyLookedAt()
    {
        var finding = Assert.Single(Run("no-memory-limit", Deployment("""{"name":"api","image":"a:1","resources":{"requests":{"memory":"64Mi"}}}""")));

        Assert.Equal("api", finding.Part);
        Assert.Equal("api has no memory limit", finding.Message);
        Assert.Contains(new InsightEvidence("resources.limits.memory", "(not set)"), finding.Evidence);
        Assert.Contains(new InsightEvidence("resources.requests.memory", "64Mi"), finding.Evidence); // show:

        Assert.Empty(Run("no-memory-limit", Deployment("""{"name":"api","resources":{"limits":{"memory":"1Gi"}}}""")));
    }

    [Fact]
    public void APodRunByAController_IsReportedOnTheController_InAScan_ButJudgedOnItsOwnInTheDrawer()
    {
        var pod = Obj("""
            {"apiVersion":"v1","kind":"Pod","metadata":{"name":"web-1","namespace":"shop",
              "ownerReferences":[{"kind":"ReplicaSet","name":"web-abc","controller":true}]},
             "spec":{"containers":[{"name":"api","image":"a:1"}]}}
            """);

        Assert.Empty(Run("no-memory-limit", pod));
        Assert.Single(InsightEngine.Evaluate([Rule("no-memory-limit")], new InsightInput([pod], Now) { Complete = false }));
    }

    [Theory]
    [InlineData("""{"name":"a"}""", "{}", true)]
    [InlineData("""{"name":"a"}""", """{"runAsNonRoot":true}""", false)]   // the pod's setting covers it
    [InlineData("""{"name":"a","securityContext":{"runAsUser":1000}}""", "{}", false)]
    [InlineData("""{"name":"a"}""", """{"runAsUser":0}""", true)]          // root, explicitly
    [InlineData("""{"name":"a","securityContext":{"runAsNonRoot":false}}""", "{}", true)]
    public void MayRunAsRoot_LooksAtTheContainer_AndThePod(string container, string podSecurity, bool flagged) =>
        Assert.Equal(flagged, Run("may-run-as-root", Deployment(container, podSecurity)).Count == 1);

    [Theory]
    [InlineData("nginx", true)]
    [InlineData("nginx:latest", true)]
    [InlineData("registry.local:5000/team/app", true)]       // the :5000 is the registry's port, not a tag
    [InlineData("nginx:1.27", false)]
    [InlineData("registry.local:5000/team/app:2.1", false)]
    [InlineData("nginx@sha256:0123abcd", false)]
    public void ImageNotPinned_MeansNoTag_OrLatest(string image, bool flagged) =>
        Assert.Equal(flagged, Run("image-not-pinned", Deployment($$"""{"name":"a","image":"{{image}}"}""")).Count == 1);

    [Fact]
    public void Privileged_AndCapabilities_AndSecretsInEnv()
    {
        var deployment = Deployment("""
            {"name":"a","image":"a:1","securityContext":{"privileged":true,"capabilities":{"add":["NET_BIND_SERVICE","SYS_ADMIN"]}},
             "env":[{"name":"DB_PASSWORD","value":"hunter2"},{"name":"API_KEY","valueFrom":{"secretKeyRef":{"name":"s","key":"k"}}},{"name":"LOG_LEVEL","value":"info"}]}
            """);

        Assert.Single(Run("privileged", deployment));
        Assert.Equal("a adds NET_BIND_SERVICE, SYS_ADMIN", Assert.Single(Run("dangerous-capabilities", deployment)).Message);
        Assert.Empty(Run("privilege-escalation", deployment)); // already "privileged"
        var secret = Assert.Single(Run("secret-in-env", deployment));
        Assert.Equal("DB_PASSWORD is set in the pod spec itself", secret.Message);
    }

    [Fact]
    public void PodStatusRules_CrashLoop_ManyRestarts_AndPending()
    {
        var pod = Obj("""
            {"apiVersion":"v1","kind":"Pod","metadata":{"name":"p","namespace":"shop","creationTimestamp":"2026-11-29T11:00:00Z"},
             "status":{"phase":"Pending",
               "conditions":[{"type":"PodScheduled","status":"False","message":"0/3 nodes are available: insufficient memory."}],
               "containerStatuses":[
                 {"name":"api","restartCount":12,"state":{"waiting":{"reason":"CrashLoopBackOff"}},"lastState":{"terminated":{"exitCode":1}}},
                 {"name":"sidecar","restartCount":7,"state":{"running":{}}}]}}
            """);

        Assert.Equal("api keeps crashing; Kubernetes waits longer before each restart (12 so far)", Assert.Single(Run("crash-looping", pod)).Message);
        Assert.Equal("sidecar", Assert.Single(Run("many-restarts", pod)).Part); // api is "keeps crashing" instead
        var pending = Assert.Single(Run("pod-pending", pod));
        Assert.Contains(pending.Evidence, e => e.Value == "0/3 nodes are available: insufficient memory.");

        var young = Obj("""{"kind":"Pod","metadata":{"name":"p","creationTimestamp":"2026-11-29T11:58:00Z"},"status":{"phase":"Pending"}}""");
        Assert.Empty(Run("pod-pending", young));
    }

    [Fact]
    public void NodeConditions()
    {
        var node = Obj("""
            {"kind":"Node","metadata":{"name":"n1"},"status":{"conditions":[
              {"type":"Ready","status":"False","reason":"KubeletNotReady"},
              {"type":"MemoryPressure","status":"True"},{"type":"DiskPressure","status":"False"}]}}
            """);

        Assert.Equal("Not ready: KubeletNotReady", Assert.Single(Run("node-not-ready", node)).Message);
        Assert.Equal("MemoryPressure", Assert.Single(Run("node-pressure", node)).Message);
    }

    [Fact]
    public void Rbac_ClusterAdminBindings_AndWildcardRoles_SkippingTheSystemOnes()
    {
        var binding = Obj("""{"kind":"ClusterRoleBinding","metadata":{"name":"ci-admin"},"roleRef":{"name":"cluster-admin"},"subjects":[{"kind":"ServiceAccount","name":"ci"}]}""");
        var system = Obj("""{"kind":"ClusterRoleBinding","metadata":{"name":"cluster-admin"},"roleRef":{"name":"cluster-admin"},"subjects":[{"kind":"Group","name":"system:masters"}]}""");
        var role = Obj("""{"kind":"ClusterRole","metadata":{"name":"too-much"},"rules":[{"apiGroups":[""],"resources":["pods"],"verbs":["get"]},{"apiGroups":["*"],"resources":["*"],"verbs":["*"]}]}""");
        var builtIn = Obj("""{"kind":"ClusterRole","metadata":{"name":"cluster-admin"},"rules":[{"apiGroups":["*"],"resources":["*"],"verbs":["*"]}]}""");

        Assert.Equal("Gives cluster-admin to ci", Assert.Single(Run("cluster-admin-binding", binding, system)).Message);
        Assert.Single(Run("wildcard-rbac", role, builtIn));
    }

    [Fact]
    public void OomKilled_ShowsTheLimit()
    {
        var pod = Obj("""
            {"kind":"Pod","metadata":{"name":"p","namespace":"shop"},
             "spec":{"containers":[{"name":"api","resources":{"limits":{"memory":"256Mi"},"requests":{"memory":"128Mi"}}}]},
             "status":{"containerStatuses":[{"name":"api","restartCount":3,"state":{"running":{}},
               "lastState":{"terminated":{"reason":"OOMKilled","exitCode":137,"finishedAt":"2026-11-29T11:30:00Z"}}}]}}
            """);

        var finding = Assert.Single(Run("oom-killed", pod));
        Assert.Equal("api was killed for using more than its 256Mi memory limit", finding.Message);
        Assert.Contains(new InsightEvidence("restarts", "3"), finding.Evidence);
        Assert.Contains(new InsightEvidence("memory request", "128Mi"), finding.Evidence);
    }

    [Fact]
    public void Quota_NearlyUsed_IsAWarning_AndUsedUp_IsCritical()
    {
        var quota = Obj("""{"kind":"ResourceQuota","metadata":{"name":"q","namespace":"shop"},"status":{"hard":{"pods":"10","requests.memory":"8Gi","limits.cpu":"4"},"used":{"pods":"10","requests.memory":"7600Mi","limits.cpu":"1"}}}""");

        var findings = Run("quota-nearly-used", quota).ToDictionary(f => f.Part!);

        Assert.Equal(["pods", "requests.memory"], findings.Keys.Order());
        Assert.Equal(InsightSeverity.Critical, findings["pods"].Severity);
        Assert.Equal(InsightSeverity.Warning, findings["requests.memory"].Severity);
    }

    [Fact]
    public void NoDisruptionBudget_UnlessOneSelectsItsPods_AndNotInTheDrawer()
    {
        var web = Deployment("""{"name":"a"}""", replicas: 3);
        var other = Obj("""{"kind":"PodDisruptionBudget","metadata":{"name":"other","namespace":"shop"},"spec":{"selector":{"matchLabels":{"app":"db"}}}}""");
        var matching = Obj("""{"kind":"PodDisruptionBudget","metadata":{"name":"web","namespace":"shop"},"spec":{"selector":{"matchLabels":{"app":"web"}}}}""");

        Assert.Single(Run("no-disruption-budget", web, other));
        Assert.Empty(Run("no-disruption-budget", web, other, matching));
        Assert.Empty(Run("no-disruption-budget", Deployment("""{"name":"a"}""", replicas: 1)));
        Assert.Empty(InsightEngine.Evaluate([Rule("no-disruption-budget")], new InsightInput([web], Now) { Complete = false }));
    }

    [Fact]
    public void NoNetworkPolicy_ForNamespacesWithPods()
    {
        var shop = Obj("""{"kind":"Namespace","metadata":{"name":"shop"}}""");
        var empty = Obj("""{"kind":"Namespace","metadata":{"name":"empty"}}""");
        var guarded = Obj("""{"kind":"Namespace","metadata":{"name":"guarded"}}""");
        var pods = new[] { "shop", "shop", "guarded" }.Select((ns, i) => Obj($$$"""{"kind":"Pod","metadata":{"name":"p{{{i}}}","namespace":"{{{ns}}}"}}"""));
        var policy = Obj("""{"kind":"NetworkPolicy","metadata":{"name":"deny","namespace":"guarded"}}""");

        var finding = Assert.Single(Run("no-network-policy", [shop, empty, guarded, policy, .. pods]));
        Assert.Equal("shop", finding.Object.Name);
        Assert.Equal("shop", InsightScan.NamespaceOf(finding));
    }

    [Fact]
    public void Affected_NamesEachObjectOnce_ThenCountsTheRest()
    {
        var names = new[] { "web", "api", "jobs", "cache" };
        var objects = names.SelectMany(ns => new[]
        {
            Obj($$$"""{"kind":"Namespace","metadata":{"name":"{{{ns}}}"}}"""),
            Obj($$$"""{"kind":"Pod","metadata":{"name":"p","namespace":"{{{ns}}}"}}"""),
        });
        var findings = Run("no-network-policy", [.. objects]).OrderBy(f => Array.IndexOf(names, f.Object.Name)).ToList();

        Assert.Equal("web, api, jobs +1 more", InsightScan.Affected(findings));
        Assert.Equal("web, api, jobs, cache", InsightScan.Affected([.. findings, .. findings], int.MaxValue)); // a finding per container repeats it
        Assert.Equal("web", InsightScan.Affected(findings.Take(1)));
        Assert.Equal("", InsightScan.Affected([]));
    }

    [Fact]
    public void UserRules_AreAdded_Replace_OrTurnOffBuiltIns_AndBadOnesAreReported()
    {
        using var temp = new TempKubeConfig();
        File.WriteAllText(Path.Combine(temp.Directory, "ours.yaml"), """
            rules:
              - id: team-label
                title: No team label
                category: reliability
                severity: info
                kinds: [ Deployment ]
                when:
                  - path: metadata.labels.team
                    exists: false
                message: "{metadata.name} has no team label"
                why: We route alerts by team.
              - id: writable-root-filesystem
                disabled: true
            """);
        File.WriteAllText(Path.Combine(temp.Directory, "single.yaml"), """
            id: single-replica
            title: One replica (ours)
            kinds: [ Deployment ]
            when: { path: spec.replicas, atMost: 1 }
            message: just one
            """);
        File.WriteAllText(Path.Combine(temp.Directory, "broken.yaml"), "id: x\ntitle: X\nkinds: [Pod]\nmessage: m\nwhen: { path: a, bigger: 1 }\n");

        var result = InsightRules.Load(temp.Directory);

        Assert.Contains(result.Rules, r => r is { Id: "team-label", Category: InsightCategory.Reliability });
        Assert.DoesNotContain(result.Rules, r => r.Id == "writable-root-filesystem");
        Assert.Equal("One replica (ours)", result.Rules.Single(r => r.Id == "single-replica").Title);
        Assert.StartsWith("broken.yaml: rule 'x': when (a): give one test", Assert.Single(result.Errors));

        var finding = Assert.Single(InsightEngine.Evaluate(result.Rules.Where(r => r.Id == "team-label"), new InsightInput([Deployment("""{"name":"a"}""")], Now)));
        Assert.Equal("web has no team label", finding.Message);
    }

    [Theory]
    [InlineData("id: a\ntitle: A\nmessage: m\nkinds: [Pod]", "when: is required")]
    [InlineData("id: a\ntitle: A\nmessage: m\nwhen: { path: x, exists: true }", "kinds: is required")]
    [InlineData("id: a\ntitle: A\nmessage: m\nanalyzer: nope", "isn't one of")]
    [InlineData("id: a\ntitle: A\nmessage: m\nkinds: [Pod]\nwhen: { path: x, matches: '(' }", "regular expression")]
    [InlineData("id: a\ntitle: A\nmessage: m\nkinds: [Pod]\nwhen: { path: x, olderThan: soon }", "duration")]
    [InlineData("id: a\ntitle: A\nmessage: m\nkinds: [Pod]\nseverity: dire\nwhen: { path: x, exists: true }", "severity")]
    public void InvalidRules_SayWhatsWrong(string yaml, string expected) =>
        Assert.Contains(expected, Assert.Throws<FormatException>(() => InsightRules.Parse(yaml, "test")).Message);

    [Fact]
    public void Numbers_CompareAsQuantities()
    {
        var rule = InsightRules.Parse("id: big\ntitle: Big\nkinds: [Pod]\nmessage: m\nwhen: { path: spec.mem, above: 1Gi }", "t")[0];
        Assert.Single(InsightEngine.Check(rule, Obj("""{"kind":"Pod","spec":{"mem":"1500Mi"}}"""), new InsightInput([], Now)));
        Assert.Empty(InsightEngine.Check(rule, Obj("""{"kind":"Pod","spec":{"mem":"512Mi"}}"""), new InsightInput([], Now)));
    }

    // the docs' example is what people will copy: it must parse, and do what it says
    [Fact]
    public void TheDocsExample_IsValid_AndWorks()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "docs", "insights-rules.md")))
        {
            folder = folder.Parent;
        }

        Assert.NotNull(folder);
        var markdown = File.ReadAllText(Path.Combine(folder.FullName, "docs", "insights-rules.md")).ReplaceLineEndings("\n");
        var yaml = System.Text.RegularExpressions.Regex.Match(markdown, "```yaml\n(.*?)```", System.Text.RegularExpressions.RegexOptions.Singleline).Groups[1].Value;
        var rules = InsightRules.Parse(yaml, "docs");

        var findings = InsightEngine.Evaluate(rules, new InsightInput([Deployment("""{"name":"api","image":"docker.io/nginx:1.27"}""")], Now));

        Assert.Equal(["approved-registry", "team-label"], findings.Select(f => f.Rule.Id).Order());
        Assert.Contains(findings, f => f.Message == "api pulls docker.io/nginx:1.27");

        // the autofix example: parses, asks with its fallback, and patches the CronJob's pod template
        var fixExample = System.Text.RegularExpressions.Regex.Matches(markdown, "```yaml\n(.*?)```", System.Text.RegularExpressions.RegexOptions.Singleline)[1].Groups[1].Value;
        var rule = Assert.Single(InsightRules.Parse(fixExample, "docs"));
        var cron = Obj("""{"kind":"CronJob","metadata":{"name":"nightly","namespace":"shop"},"spec":{"jobTemplate":{"spec":{"template":{"spec":{"containers":[{"name":"job","image":"j:1"}]}}}}}}""");
        var finding = Assert.Single(InsightEngine.Evaluate([rule], new InsightInput([cron], Now)));
        Assert.Equal("500m", Assert.Single(InsightFixes.Inputs(finding)).Default);
        Assert.Contains("\"cpu\":\"2\"", InsightFixes.PatchJson(finding, new Dictionary<string, string> { ["cpu"] = "2" }));
    }

    [Fact]
    public void ScanKinds_AreWhatTheRulesNeed()
    {
        var kinds = InsightScan.KindsFor(BuiltIns);

        Assert.Contains("Deployment", kinds);
        Assert.Contains("CronJob", kinds);           // podSpec rules
        Assert.Contains("NetworkPolicy", kinds);     // an analyzer's
        Assert.DoesNotContain("Secret", kinds);      // never listed unless a rule asks
    }
}
