using System.Text.Json;
using KubeKeel.Insights;
using KubeKeel.Metrics;
using KubeKeel.Resources;

namespace KubeKeel.Core.Tests;

public class EfficiencyInsightTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private const double Mi = 1024 * 1024;

    private static KubeObject Obj(string json) => new(JsonDocument.Parse(json).RootElement.Clone());

    private static InsightRule Rule(string id) => InsightRules.Load(null).Rules.Single(r => r.Id == id);

    private static IReadOnlyList<InsightFinding> Run(string ruleId, UsageHistory? usage, params KubeObject[] objects) =>
        RunWith(new EfficiencyThresholds(), ruleId, usage, objects);

    private static IReadOnlyList<InsightFinding> RunWith(EfficiencyThresholds efficiency, string ruleId, UsageHistory? usage, params KubeObject[] objects) =>
        InsightEngine.Evaluate([Rule(ruleId)], new InsightInput(objects, Now) { Usage = usage, Efficiency = efficiency });

    private static KubeObject Deployment(string resources, int replicas = 3, string name = "web") => Obj(
        """{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":""" + $"\"{name}\"" + ""","namespace":"shop"},"spec":{"replicas":""" + replicas +
        ""","template":{"spec":{"containers":[{"name":"api","image":"a:1","resources":""" + resources + "}]}}}}");

    private static KubeObject Pod(string name) =>
        Obj("""{"kind":"Pod","metadata":{"name":""" + $"\"{name}\"" + ""","namespace":"shop"},"spec":{"containers":[{"name":"api"}]}}""");

    private static UsageHistory History(params ContainerUsage[] containers) =>
        new(containers, TimeSpan.FromDays(7), TimeSpan.FromDays(1), "monitoring/prometheus:9090");

    private static ContainerUsage Used(string pod, double? cpuP95 = null, double? cpuPeak = null, double? memoryPeak = null, double days = 7,
        double? periods = null, double? throttled = null) =>
        new("shop", pod, "api")
        {
            CpuP95 = cpuP95, CpuPeak = cpuPeak, MemoryPeak = memoryPeak, MemoryP95 = memoryPeak, Since = Now - TimeSpan.FromDays(days),
            Periods = periods, ThrottledPeriods = throttled
        };

    // ---------- over-requested ----------

    [Fact]
    public void OverRequestedCpu_IsReportedOnTheWorkload_FromEveryPodItRan_WithARequestToFixItWith()
    {
        var usage = History(
            Used("web-7d4f9c8b6-abcde", cpuP95: 0.08, cpuPeak: 0.3),
            Used("web-5c6d7e8f9-xyz12", cpuP95: 0.12, cpuPeak: 0.4),  // an older ReplicaSet's pod: still its history
            Used("web-api-6f7g8-abcde", cpuP95: 5));                // another Deployment's ("web-api") isn't

        var finding = Assert.Single(Run("over-requested-cpu", usage, Deployment("""{"requests":{"cpu":"1"}}""")));

        Assert.Equal("Deployment", finding.Object.Kind);
        Assert.Equal("api", finding.Part);
        Assert.Equal("api asks for 1000m CPU but uses 120m or less 95% of the time", finding.Message);
        Assert.Contains(new InsightEvidence("held back in all", "2640m (3 × 880m)"), finding.Evidence);
        Assert.Contains(finding.Evidence, e => e.Label == "history" && e.Value.Contains("2 pods"));

        // 120m plus a quarter; patched into the template
        Assert.Equal("150m", Assert.Single(InsightFixes.Inputs(finding)).Default);
        Assert.True(InsightFixes.CanFix(finding));
        Assert.Contains("""{"spec":{"template":{"spec":{"containers":[{"name":"api","resources":{"requests":{"cpu":"150m"}}}]}}}}""",
            InsightFixes.PatchJson(finding, new Dictionary<string, string> { ["cpu"] = "150m" }));
    }

    [Theory]
    [InlineData(0.08, 7, "180m", false)]  // 100m suggested: not enough back to be worth a rollout
    [InlineData(0.5, 7, "1", false)]      // 625m suggested: not under half
    [InlineData(0.05, 0.5, "1", false)]   // half a day of history
    [InlineData(0.05, 7, "1", true)]
    public void OverRequestedCpu_OnlyWhenItsWorthIt_AndTheresHistory(double p95, double days, string request, bool flagged) =>
        Assert.Equal(flagged, Run("over-requested-cpu", History(Used("web-7d4f9c8b6-abcde", cpuP95: p95, days: days)),
            Deployment("""{"requests":{"cpu":""" + $"\"{request}\"" + "}}")).Count == 1);

    [Fact]
    public void OverRequested_SaysNothing_WithoutPrometheus_OrScaledToZero_OrWithNoRequest()
    {
        var usage = History(Used("web-7d4f9c8b6-abcde", cpuP95: 0.01, memoryPeak: 10 * Mi));

        Assert.Empty(Run("over-requested-cpu", null, Deployment("""{"requests":{"cpu":"1"}}""")));
        Assert.Empty(Run("over-requested-cpu", usage, Deployment("""{"requests":{"cpu":"1"}}""", replicas: 0)));
        Assert.Empty(Run("over-requested-memory", usage, Deployment("{}")));
    }

    [Fact]
    public void OverRequestedMemory_GoesByTheMostItUsed_AndNotesAnAutoscalerOnMemory()
    {
        var hpa = Obj("""
            {"kind":"HorizontalPodAutoscaler","metadata":{"name":"web","namespace":"shop"},
             "spec":{"scaleTargetRef":{"kind":"Deployment","name":"web"},
                     "metrics":[{"type":"Resource","resource":{"name":"memory","target":{"type":"Utilization","averageUtilization":70}}}]}}
            """);
        var usage = History(Used("web-7d4f9c8b6-abcde", memoryPeak: 300 * Mi));

        var finding = Assert.Single(Run("over-requested-memory", usage, Deployment("""{"requests":{"memory":"2Gi"},"limits":{"memory":"2Gi"}}"""), hpa));

        Assert.Equal("api asks for 2Gi memory but has used at most 300Mi", finding.Message);
        Assert.Equal("368Mi", Assert.Single(InsightFixes.Inputs(finding)).Default); // 300Mi plus a fifth, up to 16Mi
        Assert.Contains(finding.Evidence, e => e.Label == "autoscaler" && e.Value.StartsWith("web scales it on memory use"));

        // it uses most of it: nothing worth giving back
        Assert.Empty(Run("over-requested-memory", History(Used("web-7d4f9c8b6-abcde", memoryPeak: 1500 * Mi)),
            Deployment("""{"requests":{"memory":"2Gi"}}""")));
    }

    // ---------- throttled ----------

    [Fact]
    public void CpuThrottled_CountsThePodsRunningNow_AndSuggestsAHigherLimit()
    {
        var usage = History(
            Used("web-7d4f9c8b6-abcde", cpuPeak: 0.5, periods: 10_000, throttled: 4_000),
            Used("web-5c6d7e8f9-xyz12", cpuPeak: 0.5, periods: 10_000, throttled: 0)); // gone: before the last rollout
        var deployment = Deployment("""{"requests":{"cpu":"250m"},"limits":{"cpu":"500m"}}""");

        var finding = Assert.Single(Run("cpu-throttled", usage, deployment, Pod("web-7d4f9c8b6-abcde")));

        Assert.Equal("api is held back by its 500m CPU limit 40% of the time it runs", finding.Message);
        Assert.Equal("750m", Assert.Single(InsightFixes.Inputs(finding)).Default); // half as much again (more than 500m × 1.25)

        // no limit, no throttling; too little running to judge
        Assert.Empty(Run("cpu-throttled", usage, Deployment("""{"requests":{"cpu":"250m"}}"""), Pod("web-7d4f9c8b6-abcde")));
        Assert.Empty(Run("cpu-throttled", History(Used("web-7d4f9c8b6-abcde", periods: 500, throttled: 400)), deployment, Pod("web-7d4f9c8b6-abcde")));
    }

    // ---------- unused volume claims ----------

    private static KubeObject Claim(string name, string phase = "Bound", double hoursOld = 48, string owners = "") => Obj(
        """{"kind":"PersistentVolumeClaim","metadata":{"name":""" + $"\"{name}\"" + ""","namespace":"shop","creationTimestamp":""" +
        $"\"{Now - TimeSpan.FromHours(hoursOld):O}\"" + owners + """},"spec":{"storageClassName":"fast","volumeName":"pv-1"},"status":{"phase":""" +
        $"\"{phase}\"" + ""","capacity":{"storage":"10Gi"}}}""");

    [Fact]
    public void UnusedVolumeClaim_UnlessAPodOrATemplateMountsIt()
    {
        var pod = Obj("""{"kind":"Pod","metadata":{"name":"p","namespace":"shop"},"spec":{"volumes":[{"name":"d","persistentVolumeClaim":{"claimName":"in-use"}}]}}""");
        var idle = Obj("""
            {"kind":"Deployment","metadata":{"name":"idle","namespace":"shop"},
             "spec":{"replicas":0,"template":{"spec":{"volumes":[{"name":"d","persistentVolumeClaim":{"claimName":"scaled-to-zero"}}]}}}}
            """);

        var findings = Run("unused-volume-claim", null, pod, idle,
            Claim("in-use"), Claim("scaled-to-zero"), Claim("orphan"),
            Claim("new", hoursOld: 0.2), Claim("pending", phase: "Pending"),
            Claim("ephemeral", owners: ""","ownerReferences":[{"kind":"Pod","name":"p","controller":true}]"""));

        var finding = Assert.Single(findings);
        Assert.Equal("orphan", finding.Object.Name);
        Assert.Equal("10Gi (fast) that no pod or workload mounts", finding.Message);
    }

    [Fact]
    public void UnusedVolumeClaim_AStatefulSetsClaimBeyondItsReplicas()
    {
        var set = Obj("""
            {"kind":"StatefulSet","metadata":{"name":"db","namespace":"shop"},
             "spec":{"replicas":2,"volumeClaimTemplates":[{"metadata":{"name":"data"}}],"template":{"spec":{"containers":[{"name":"db"}]}}}}
            """);

        var finding = Assert.Single(Run("unused-volume-claim", null, set, Claim("data-db-0"), Claim("data-db-1"), Claim("data-db-2")));

        Assert.Equal("data-db-2", finding.Object.Name);
        Assert.Equal("Kept from StatefulSet db's replica 2, which it no longer runs (2 now)", finding.Message);
    }

    // ---------- autoscalers ----------

    private static KubeObject Autoscaler(string spec) =>
        Obj("""{"kind":"HorizontalPodAutoscaler","metadata":{"name":"web","namespace":"shop"},"spec":{"scaleTargetRef":{"kind":"Deployment","name":"web"}""" + spec + "}}");

    [Fact]
    public void AutoscalerWithoutRequests_OnUtilization_OfAResourceAContainerDoesntRequest()
    {
        var noRequests = Deployment("{}");

        var finding = Assert.Single(Run("autoscaler-without-requests", null, noRequests, Autoscaler("")));     // CPU, by default
        Assert.Equal("cpu", finding.Part);
        Assert.Equal("Scales Deployment web on cpu use, but container api has no cpu request: it can't work out the use, so it doesn't scale", finding.Message);
        Assert.Contains(new InsightEvidence("on", "cpu: 80% of the request (the default)"), finding.Evidence);

        Assert.Single(Run("autoscaler-without-requests", null, noRequests, Autoscaler(""","targetCPUUtilizationPercentage":60""")));  // autoscaling/v1
        Assert.Empty(Run("autoscaler-without-requests", null, Deployment("""{"requests":{"cpu":"100m"}}"""), Autoscaler("")));
        Assert.Empty(Run("autoscaler-without-requests", null, noRequests,                                                    // AverageValue needs none
            Autoscaler(""","metrics":[{"type":"Resource","resource":{"name":"cpu","target":{"type":"AverageValue","averageValue":"200m"}}}]""")));
        Assert.Empty(Run("autoscaler-without-requests", null, Autoscaler("")));                                              // its target wasn't listed
    }

    // ---------- finished Jobs ----------

    [Theory]
    [InlineData("""{"completionTime":"2026-12-10T00:00:00Z","succeeded":1}""", "", "", true)]
    [InlineData("""{"conditions":[{"type":"Failed","status":"True","lastTransitionTime":"2026-12-01T00:00:00Z"}],"failed":6}""", "", "", true)]
    [InlineData("""{"completionTime":"2026-12-12T06:00:00Z"}""", "", "", false)]                     // today
    [InlineData("""{"completionTime":"2026-12-10T00:00:00Z"}""", ""","ttlSecondsAfterFinished":600""", "", false)]
    [InlineData("""{"completionTime":"2026-12-10T00:00:00Z"}""", "", ""","ownerReferences":[{"kind":"CronJob","name":"nightly","controller":true}]""", false)]
    [InlineData("""{"active":1}""", "", "", false)]                                                     // still running
    public void FinishedJobKept_WithoutATtl_UnlessACronJobOwnsIt(string status, string spec, string owners, bool flagged) =>
        Assert.Equal(flagged, Run("finished-job-kept", null,
            Obj("{\"kind\":\"Job\",\"metadata\":{\"name\":\"migrate\",\"namespace\":\"shop\"" + owners + "},\"spec\":{\"template\":{}" + spec + "},\"status\":" + status + "}")).Count == 1);

    // ---------- reading the history ----------

    private static string Vector(params (string Pod, double Value)[] series) =>
        """{"status":"success","data":{"resultType":"vector","result":[""" +
        string.Join(",", series.Select(s => $$"""{"metric":{"namespace":"shop","pod":"{{s.Pod}}","container":"api"},"value":[1765540800,"{{s.Value}}"]}""")) +
        "]}}";

    private static string Query(string path) => Uri.UnescapeDataString(path[(path.IndexOf("query=", StringComparison.Ordinal) + 6)..].Split('&')[0]);

    [Fact]
    public async Task UsageHistory_IsAFewQueriesForTheNamespace_PerContainer()
    {
        var api = new FakeKubeApi
        {
            OnGet = path => Query(path) switch
            {
                var q when q.StartsWith("quantile_over_time(0.95, ((sum by") => FakeKubeApi.Json(Vector(("web-1", 0.1), ("web-2", 0.2))),
                var q when q.StartsWith("max_over_time(((max by") => FakeKubeApi.Json(Vector(("web-1", 300 * Mi))),
                var q when q.StartsWith("min_over_time(timestamp") => FakeKubeApi.Json(Vector(("web-1", 1765000000))),
                var q when q.Contains("cfs_throttled") => FakeKubeApi.Json(Vector(("web-1", 250))),
                _ => FakeKubeApi.Json(Vector())
            }
        };

        var (history, problem) = await UsageHistoryReader.ReadAsync(api, new PrometheusEndpoint("monitoring", "prometheus", "9090"), "shop", Now);

        Assert.Null(problem);
        Assert.Equal(UsageHistoryReader.Queries("shop", new EfficiencyThresholds()).Count, api.Gets.Count);
        Assert.All(api.Gets, p => Assert.Contains("namespace=\"shop\"", Query(p)));
        Assert.All(api.Gets, p => Assert.EndsWith($"&time={Now.ToUnixTimeSeconds()}", p));

        var web1 = history!.InNamespace("shop").Single(c => c.Pod == "web-1");
        Assert.Equal(0.1, web1.CpuP95);
        Assert.Equal(300 * Mi, web1.MemoryPeak);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1765000000), web1.Since);
        Assert.Equal(250, web1.ThrottledPeriods);
        Assert.Equal(0.2, history.InNamespace("shop").Single(c => c.Pod == "web-2").CpuP95);
    }

    [Fact]
    public async Task UsageHistory_NotAllowed_IsAProblem_NotAnException()
    {
        var api = new FakeKubeApi { OnGet = _ => throw new KubeKeel.Api.KubeApiException(System.Net.HttpStatusCode.Forbidden, "forbidden") };

        var (history, problem) = await UsageHistoryReader.ReadAsync(api, new PrometheusEndpoint("monitoring", "prometheus", "9090"), null, Now);

        Assert.Null(history);
        Assert.Contains("services/proxy", problem);
    }

    [Fact]
    public void OnlyTheRightSizingRules_NeedHistory()
    {
        var rules = InsightRules.Load(null).Rules;

        Assert.True(InsightScan.NeedsHistory(rules));
        Assert.False(InsightScan.NeedsHistory(rules.Where(r => r.Id is "unused-volume-claim" or "no-requests" or "memory-near-limit")));
        Assert.Contains("HorizontalPodAutoscaler", InsightScan.KindsFor(rules));
        Assert.Contains("PersistentVolumeClaim", InsightScan.KindsFor(rules));
    }

    // ---------- thresholds (Settings → Insights) ----------

    [Fact]
    public void Thresholds_DecideWhatsReported_AndWhatsSuggested()
    {
        var deployment = Deployment("""{"requests":{"cpu":"400m"}}""");
        var usage = History(Used("web-7d4f9c8b6-abcde", cpuP95: 0.2, days: 2));

        // 250m suggested by default: not under half of 400m
        Assert.Empty(Run("over-requested-cpu", usage, deployment));

        // no headroom and a smaller cut asked for: 200m, a 50% cut, reported
        var finding = Assert.Single(RunWith(new EfficiencyThresholds { CpuHeadroomPercent = 0, MinimumReductionPercent = 25 }, "over-requested-cpu", usage, deployment));
        Assert.Equal("200m", Assert.Single(InsightFixes.Inputs(finding)).Default);

        // more history wanted than there is
        Assert.Empty(RunWith(new EfficiencyThresholds { CpuHeadroomPercent = 0, MinimumReductionPercent = 25, MinimumHistoryHours = 72 }, "over-requested-cpu", usage, deployment));
    }

    [Fact]
    public void Thresholds_SetTheThrottlingShare_AndTheMemorySaving()
    {
        var throttled = History(Used("web-7d4f9c8b6-abcde", cpuPeak: 0.4, periods: 10_000, throttled: 1_500)); // 15%
        var limited = Deployment("""{"limits":{"cpu":"500m"}}""");
        Assert.Empty(Run("cpu-throttled", throttled, limited, Pod("web-7d4f9c8b6-abcde")));
        var finding = Assert.Single(RunWith(new EfficiencyThresholds { ThrottledPercent = 10 }, "cpu-throttled", throttled, limited, Pod("web-7d4f9c8b6-abcde")));
        Assert.Equal("750m", Assert.Single(InsightFixes.Inputs(finding)).Default);   // 500m plus 50%

        // doubled instead; and when its busiest plus the headroom is more, that
        finding = Assert.Single(RunWith(new EfficiencyThresholds { ThrottledPercent = 10, ThrottleLimitIncreasePercent = 100 }, "cpu-throttled", throttled, limited, Pod("web-7d4f9c8b6-abcde")));
        Assert.Equal("1000m", Assert.Single(InsightFixes.Inputs(finding)).Default);
        finding = Assert.Single(RunWith(new EfficiencyThresholds { ThrottledPercent = 10, ThrottleLimitIncreasePercent = 10, CpuHeadroomPercent = 100 }, "cpu-throttled", throttled, limited, Pod("web-7d4f9c8b6-abcde")));
        Assert.Equal("800m", Assert.Single(InsightFixes.Inputs(finding)).Default);   // 400m busiest × 2, over 550m

        // 512Mi asked, 100Mi used at most: 128Mi suggested, 384Mi back; not enough if 512Mi back is wanted
        var memory = History(Used("web-7d4f9c8b6-abcde", memoryPeak: 100 * Mi));
        var requested = Deployment("""{"requests":{"memory":"512Mi"}}""");
        Assert.Single(Run("over-requested-memory", memory, requested));
        Assert.Empty(RunWith(new EfficiencyThresholds { MinimumMemorySavingMi = 512 }, "over-requested-memory", memory, requested));
    }

    [Fact]
    public void Thresholds_FromAHandEditedFile_AreKeptWithinRange()
    {
        var t = new EfficiencyThresholds { HistoryDays = 90, MinimumHistoryHours = 5000, ThrottledPercent = 0, MinimumReductionPercent = 100, CpuHeadroomPercent = -5, ThrottleLimitIncreasePercent = 0 }.Normalized();

        Assert.Equal(EfficiencyThresholds.Limits.MaxHistoryDays, t.HistoryDays);
        Assert.Equal(t.HistoryDays * 24, t.MinimumHistoryHours); // no more than the history
        Assert.Equal(1, t.ThrottledPercent);
        Assert.Equal(99, t.MinimumReductionPercent);
        Assert.Equal(0, t.CpuHeadroomPercent);
        Assert.Equal(1, t.ThrottleLimitIncreasePercent);
        Assert.Equal(new EfficiencyThresholds(), new EfficiencyThresholds().Normalized()); // the defaults are in range
    }

    [Fact]
    public void Thresholds_SetHowFarBackPrometheusIsAsked_AndWhetherAScanStillCoversThem()
    {
        var efficiency = new EfficiencyThresholds { HistoryDays = 14, ThrottleWindowHours = 6 };
        var queries = UsageHistoryReader.Queries(null, efficiency);

        Assert.All(queries.Where(q => q.What is not ("periods" or "throttled")), q => Assert.Contains("[14d:", q.Query));
        Assert.All(queries.Where(q => q.What is "periods" or "throttled"), q => Assert.Contains("[6h]", q.Query));

        var scan = new InsightScanResult([], new Dictionary<string, ResourceType>(), new Dictionary<string, KubeObject>(), [], Now)
        {
            Usage = new UsageHistory([], efficiency.History, efficiency.ThrottleWindow, "p")
        };
        Assert.True(scan.UsageCovers(efficiency with { CpuHeadroomPercent = 50 })); // evaluate again
        Assert.False(scan.UsageCovers(efficiency with { HistoryDays = 7 }));        // ask Prometheus again
        Assert.Equal(efficiency.History, scan.Input(efficiency: efficiency).Usage!.Window);
    }

    [Fact]
    public void Thresholds_AreSavedWithTheSettings_AndAnOldFileGetsTheDefaults()
    {
        var path = Path.Combine(Path.GetTempPath(), "KubeKeel-tests", Guid.NewGuid().ToString("N"), "settings.json");
        Assert.Equal(new EfficiencyThresholds(), new KubeKeel.Settings.SettingsService(path).Current.EfficiencyInEffect);

        new KubeKeel.Settings.SettingsService(path).Update(s => s with { Efficiency = s.Efficiency with { HistoryDays = 3 } });

        var saved = File.ReadAllText(path);
        Assert.Contains("\"HistoryDays\": 3", saved);
        Assert.DoesNotContain("MostOfRequest", saved); // worked out, not stored
        Assert.Equal(3, new KubeKeel.Settings.SettingsService(path).Current.EfficiencyInEffect.HistoryDays);

        File.WriteAllText(path, """{ "Efficiency": null }""");
        Assert.Equal(new EfficiencyThresholds(), new KubeKeel.Settings.SettingsService(path).Current.EfficiencyInEffect);
    }

    // ---------- runtimes that report pods only (Docker Desktop's cri-dockerd) ----------

    [Fact]
    public void UsageHistory_AsksForThePodsCgroup_WhereThereIsNothingPerContainer()
    {
        var cpu = UsageHistoryReader.Queries("shop", new EfficiencyThresholds()).Single(q => q.What == "cpu-p95").Query;

        Assert.Contains("or on(namespace,pod)", cpu);
        Assert.Contains("sum by (namespace,pod) (rate(container_cpu_usage_seconds_total{container=\"\",id=~", cpu);
        Assert.Contains("namespace=\"shop\"}[5m])", cpu); // both halves in the namespace
    }

    [Fact]
    public async Task WholePodUse_StandsForTheContainer_OnlyWhenItsThePodsOnlyOne()
    {
        // no container label: the whole pod's
        var api = new FakeKubeApi
        {
            OnGet = path => FakeKubeApi.Json(Query(path).StartsWith("quantile_over_time(0.95, ((sum by")
                ? """{"status":"success","data":{"result":[{"metric":{"namespace":"shop","pod":"web-7d4f9c8b6-abcde"},"value":[1765540800,"0.01"]}]}}"""
                : Query(path).StartsWith("min_over_time(timestamp")
                    ? """{"status":"success","data":{"result":[{"metric":{"namespace":"shop","pod":"web-7d4f9c8b6-abcde"},"value":[1765000000,"1765000000"]}]}}"""
                    : """{"status":"success","data":{"result":[]}}""")
        };
        var (history, _) = await UsageHistoryReader.ReadAsync(api, new PrometheusEndpoint("monitoring", "prometheus", "9090"), "shop", Now);
        Assert.True(Assert.Single(history!.Containers).WholePod);

        var finding = Assert.Single(Run("over-requested-cpu", history, Deployment("""{"requests":{"cpu":"1"}}""")));
        Assert.Contains(finding.Evidence, e => e.Label == "history" && e.Value.Contains("measured for the whole pod"));

        // two containers: the pod's use can't be split between them
        var two = Obj("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"web","namespace":"shop"},
             "spec":{"replicas":1,"template":{"spec":{"containers":[
               {"name":"api","resources":{"requests":{"cpu":"1"}}},{"name":"proxy","resources":{"requests":{"cpu":"1"}}}]}}}}
            """);
        Assert.Empty(Run("over-requested-cpu", history, two));
    }
}
