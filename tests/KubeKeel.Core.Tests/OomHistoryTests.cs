using System.Net;
using System.Text.Json;
using KubeKeel.Api;
using KubeKeel.Insights;
using KubeKeel.Metrics;
using KubeKeel.Resources;

namespace KubeKeel.Core.Tests;

public class OomHistoryTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Step = TimeSpan.FromMinutes(1);
    private const double Mi = 1024 * 1024;
    private const double Limit = 1024 * Mi;

    /// <summary>Runs back to back, a point a minute, each a function of the minute into the run; restarts between.</summary>
    private static (MetricSeries Memory, MetricSeries Restarts) Pod(string name, int runs, int minutes, Func<int, double> value, bool lastKilled = true)
    {
        var memory = new List<(DateTimeOffset, double)>();
        var restarts = new List<(DateTimeOffset, double)>();
        var count = 0;
        var t = Start;
        for (var run = 0; run < runs; run++)
        {
            for (var m = 0; m < minutes; m++, t += Step)
            {
                memory.Add((t, value(m)));
                restarts.Add((t, count));
            }

            if (run < runs - 1 || lastKilled)
            {
                count++; // killed: the count goes up by the next scrape
            }
        }

        restarts.Add((t, count));
        return (new MetricSeries(name, memory), new MetricSeries(name, restarts));
    }

    private static OomHistory Classify(params (MetricSeries Memory, MetricSeries Restarts)[] pods) =>
        OomHistoryReader.Classify(pods.Select(p => p.Memory).ToList(), pods.Select(p => p.Restarts).ToList(), Limit, TimeSpan.FromHours(6), Step, "monitoring/prometheus:9090");

    [Fact]
    public void RisingToAPlateauNearTheLimit_NeedsMore_WithALimitFromItsPeak()
    {
        // up to 950Mi in five minutes, then flat, three runs
        var h = Classify(Pod("web-1", 3, 30, m => Math.Min(950, 200 + m * 150) * Mi));

        Assert.Equal(MemoryPattern.NeedsMore, h.Pattern);
        Assert.Contains("about 950Mi, 93% of its 1Gi limit", h.Evidence[0]);
        Assert.Contains("3 of the 3 runs that ended in a kill", h.Evidence[0]);
        Assert.Equal("1280Mi", h.SuggestedLimit); // killed at 1Gi, so a quarter above that (more than 1.25 × the 950Mi seen)
        Assert.Equal(3, h.Restarts);
    }

    [Fact]
    public void ClimbingSteadilyFromEveryStart_IsALeak_AndABiggerLimitOnlyDelaysIt()
    {
        var h = Classify(Pod("web-1", 2, 40, m => (200 + m * 20) * Mi), Pod("web-2", 2, 40, m => (220 + m * 20) * Mi));

        Assert.Equal(MemoryPattern.Leak, h.Pattern);
        Assert.Contains("about 1.2Gi an hour", h.Evidence[0]); // 20Mi a minute
        Assert.Contains("it would still be killed", h.Evidence[1]);
        Assert.Null(h.SuggestedLimit);
    }

    [Fact]
    public void KilledWhileWellUnderTheLimit_IsASpike()
    {
        var h = Classify(Pod("web-1", 3, 30, m => (300 + m % 3 * 10) * Mi));

        Assert.Equal(MemoryPattern.Spike, h.Pattern);
        Assert.Contains("about 310Mi, 30% of its 1Gi limit", h.Evidence[0]);
    }

    [Fact]
    public void KilledFasterThanItsScraped_RunsOutAtStart()
    {
        // a kill every minute: never more than a point or two between
        var h = Classify(Pod("hog-1", 8, 1, _ => 60 * Mi), Pod("hog-2", 8, 1, _ => 60 * Mi));

        Assert.Equal(MemoryPattern.AtStart, h.Pattern);
        Assert.Contains("each time within about 1m of starting", h.Evidence[0]);
    }

    [Fact]
    public void CrashLoopBackOffs_IdleWaits_AreNotRuns_SoItsAtStart_NotASpike()
    {
        // as Docker Desktop reports memory-hog: the pod's memory, about zero while it waits to be restarted, a
        // reading near the limit now and then; the waits grow (10s, 20s, 40s... up to 5 minutes)
        var memory = new List<(DateTimeOffset, double)>();
        var restarts = new List<(DateTimeOffset, double)>();
        var t = Start;
        for (var kill = 0; kill < 6; kill++)
        {
            memory.Add((t, 64 * Mi));
            restarts.Add((t, kill));
            t += Step;
            for (var wait = 0; wait < Math.Min(5, 1 << kill); wait++, t += Step)
            {
                memory.Add((t, 0.3 * Mi)); // nothing running: just the pod's own cgroup
                restarts.Add((t, kill + 1));
            }
        }

        var h = OomHistoryReader.Classify([new MetricSeries("hog-1", memory)], [new MetricSeries("hog-1", restarts)], 64 * Mi, TimeSpan.FromHours(1), Step, "p");

        Assert.Equal(MemoryPattern.AtStart, h.Pattern);
    }

    [Fact]
    public void NoKillsInTheRange_IsUnclear_AndSaysWhy()
    {
        var h = Classify(Pod("web-1", 1, 60, m => (500 + m) * Mi, lastKilled: false));

        Assert.Equal(MemoryPattern.Unclear, h.Pattern);
        Assert.Contains("hasn't been restarted", h.Evidence[0]);
    }

    [Fact]
    public void RunsThatDisagree_AreUnclear()
    {
        var plateau = Pod("web-1", 1, 30, m => Math.Min(950, 200 + m * 150) * Mi);
        var spike = Pod("web-2", 1, 30, _ => 300 * Mi);

        var h = Classify(plateau, spike);

        Assert.Equal(MemoryPattern.Unclear, h.Pattern);
        Assert.Contains("don't agree", h.Evidence[0]);
    }

    [Fact]
    public void WithoutTheRestartCount_ADropToUnderHalfIsARestart()
    {
        var (memory, _) = Pod("web-1", 3, 30, m => Math.Min(950, 200 + m * 150) * Mi);

        var runs = OomHistoryReader.Runs([memory], [], Limit, Step);

        Assert.Equal(3, runs.Count);
        Assert.True(runs[0].Killed);
    }

    [Fact]
    public void AGapInTheScrapes_EndsARun_WithoutCallingItAKill()
    {
        var points = Enumerable.Range(0, 10).Select(m => (Start + TimeSpan.FromMinutes(m), 500 * Mi))
            .Concat(Enumerable.Range(30, 10).Select(m => (Start + TimeSpan.FromMinutes(m), 500 * Mi))).ToList();
        var restarts = new MetricSeries("web-1", points.Select(p => (p.Item1, 0.0)).ToList());

        var runs = OomHistoryReader.Runs([new MetricSeries("web-1", points)], [restarts], Limit, Step);

        Assert.Equal(2, runs.Count);
        Assert.False(runs[0].Killed);
    }

    [Fact]
    public void TheWindow_IsAboutFourUsualRuns_BetweenAnHourAndThreeDays()
    {
        KubeObject Pod(TimeSpan age, int restarts) => new(JsonDocument.Parse(
            "{\"metadata\":{\"name\":\"p\"},\"status\":{\"startTime\":\"" + (Start - age).ToString("O") +
            "\",\"containerStatuses\":[{\"name\":\"app\",\"restartCount\":" + restarts + "}]}}").RootElement.Clone(), "Pod", "v1");

        Assert.Equal(TimeSpan.FromHours(8), OomHistoryReader.Window(Pod(TimeSpan.FromHours(10), 5), "app", Start).Range); // runs of 2h
        Assert.Equal(TimeSpan.FromHours(1), OomHistoryReader.Window(Pod(TimeSpan.FromMinutes(10), 10), "app", Start).Range);
        Assert.Equal(TimeSpan.FromDays(3), OomHistoryReader.Window(Pod(TimeSpan.FromDays(30), 1), "app", Start).Range);
        Assert.Equal(TimeSpan.FromSeconds(48), OomHistoryReader.Window(Pod(TimeSpan.FromHours(10), 5), "app", Start).Step); // 8h / 600 points
    }
}

public class OomHistoryDiagnosisTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private static KubeObject Obj(string json, string kind, string apiVersion = "v1") => new(JsonDocument.Parse(json).RootElement.Clone(), kind, apiVersion);

    private static readonly KubeObject Pod = Obj(
        """{"metadata":{"name":"web-abc-x1","namespace":"shop","ownerReferences":[{"kind":"ReplicaSet","name":"web-abc","uid":"rs-1","controller":true}]},""" +
        """ "spec":{"containers":[{"name":"app","image":"a:1","resources":{"limits":{"memory":"1Gi"}}}]},""" +
        "\"status\":{\"startTime\":\"" + Now.AddHours(-4).ToString("O") +
        "\",\"containerStatuses\":[{\"name\":\"app\",\"restartCount\":4,\"lastState\":{\"terminated\":{\"reason\":\"OOMKilled\"}}}]}}", "Pod");

    private static OomHistory History(MemoryPattern pattern, string? suggested = null) =>
        new(pattern, ["what it showed"], TimeSpan.FromHours(4), "monitoring/prometheus:9090") { SuggestedLimit = suggested, Restarts = 4 };

    [Fact]
    public void AClearHistory_ReplacesTheGuessFromNow()
    {
        var sibling = Obj(Pod.Json.GetRawText().Replace("web-abc-x1", "web-abc-x2"), "Pod");
        var withoutHistory = OomDiagnoser.Analyze(new OomInput(Pod, "app", Now) { Siblings = [sibling] });
        Assert.Contains(withoutHistory.Causes, c => c.Id == "needs-more");

        var d = OomDiagnoser.Analyze(new OomInput(Pod, "app", Now) { Siblings = [sibling], History = History(MemoryPattern.Leak) });

        Assert.DoesNotContain(d.Causes, c => c.Id == "needs-more");
        var leak = Assert.Single(d.Causes, c => c.Id == "leak");
        Assert.Equal(["what it showed"], leak.Evidence);
        Assert.True(leak.Actions.HasFlag(DiagnosisAction.HeapDump));
        Assert.Contains(d.Facts, f => f.Label == "memory history" && f.Value.Contains("4h"));
    }

    [Fact]
    public void AnUnclearHistory_LeavesTheGuess_AndSaysWhy()
    {
        var sibling = Obj(Pod.Json.GetRawText().Replace("web-abc-x1", "web-abc-x2"), "Pod");

        var d = OomDiagnoser.Analyze(new OomInput(Pod, "app", Now) { Siblings = [sibling], History = History(MemoryPattern.Unclear) });

        Assert.Contains(d.Causes, c => c.Id == "needs-more");
        Assert.Contains(d.Gaps, g => g.Contains("doesn't settle") && g.Contains("what it showed"));
    }

    [Fact]
    public void TheLimitFix_IsSizedFromTheHistory()
    {
        var rs = Obj("""{"metadata":{"name":"web-abc","namespace":"shop","ownerReferences":[{"kind":"Deployment","name":"web","controller":true}]}}""", "ReplicaSet", "apps/v1");
        var deployment = Obj("""{"metadata":{"name":"web","namespace":"shop"}}""", "Deployment", "apps/v1");
        var d = OomDiagnoser.Analyze(new OomInput(Pod, "app", Now) { History = History(MemoryPattern.NeedsMore, "1216Mi") }) with { Controllers = [rs, deployment] };

        var fix = OomDiagnoser.LimitFix(InsightRules.Load(null).Rules.Single(r => r.Id == "oom-killed"), d, Now);

        Assert.Equal("1216Mi", fix!.Suggestions["memory"]);
        Assert.Equal(DiagnosisLikelihood.Likely, Assert.Single(d.Causes, c => c.Id == "limit-too-low").Likelihood);
    }

    [Fact]
    public async Task Read_FallsBackToThePodsMemory_WhereThatsAllThereIs()
    {
        var queries = new List<string>();
        var api = new FakeKubeApi
        {
            OnGet = path =>
            {
                var query = Uri.UnescapeDataString(path[(path.IndexOf("query=", StringComparison.Ordinal) + 6)..path.IndexOf('&')]);
                queries.Add(query);
                var result = query.Contains("container=\"app\"") && query.Contains("working_set")
                    ? "[]" // Docker Desktop: no container-level series
                    : query.Contains("working_set")
                        ? """[{"metric":{"pod":"web-abc-x1"},"values":[[1797000000,"1000"],[1797000060,"2000"]]}]"""
                        : "[]";
                return JsonDocument.Parse("""{"status":"success","data":{"result":""" + result + "}}").RootElement.Clone();
            }
        };
        var rs = Obj("""{"metadata":{"name":"web-abc","namespace":"shop"}}""", "ReplicaSet", "apps/v1");

        var (history, problem) = await OomHistoryReader.ReadAsync(api, new PrometheusEndpoint("monitoring", "prometheus", "9090"), Pod, "app", [rs], 1024m * 1024 * 1024, Now);

        Assert.Null(problem);
        Assert.True(history!.PodLevel);
        Assert.Contains(queries, q => q.Contains("pod=~\"web-abc-[a-z0-9]{5}\"")); // the ReplicaSet's pods, past ones too
    }

    [Fact]
    public async Task Read_NotAllowedToProxyToPrometheus_IsAProblem_NotAnException()
    {
        var api = new FakeKubeApi { OnGet = _ => throw new KubeApiException(HttpStatusCode.Forbidden, "forbidden") };

        var (history, problem) = await OomHistoryReader.ReadAsync(api, new PrometheusEndpoint("monitoring", "prometheus", "9090"), Pod, "app", [], null, Now);

        Assert.Null(history);
        Assert.Contains("services/proxy", problem);
    }
}
