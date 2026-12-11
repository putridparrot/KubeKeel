using System.Globalization;
using KubeKeel.Api;
using KubeKeel.Metrics;
using KubeKeel.Resources;

namespace KubeKeel.Insights;

/// <summary>What a container's memory over time says about why it keeps being killed.</summary>
public enum MemoryPattern
{
    /// <summary>Climbs steadily from every start until it's killed: a leak, which a bigger limit only delays.</summary>
    Leak,

    /// <summary>Rises, then settles close to the limit: what it needs for its work is more than the limit.</summary>
    NeedsMore,

    /// <summary>Usually well under the limit, then killed without climbing first: a sudden need (a big request, a batch).</summary>
    Spike,

    /// <summary>Killed so soon after starting that there's nothing between: it needs more than its limit just to start.</summary>
    AtStart,

    /// <summary>The history doesn't settle it (too little of it, or runs that disagree); <see cref="OomHistory.Evidence"/> says why.</summary>
    Unclear
}

/// <summary>One run of the container: from a start (or the start of the history) to a kill (or now).</summary>
public sealed record MemoryRun(string Pod, IReadOnlyList<(DateTimeOffset Time, double Value)> Points, bool Killed)
{
    public TimeSpan Duration => Points.Count == 0 ? TimeSpan.Zero : Points[^1].Time - Points[0].Time;
}

/// <param name="Range">How far back it looked.</param>
/// <param name="Source">Where it came from (the Prometheus endpoint).</param>
public sealed record OomHistory(MemoryPattern Pattern, IReadOnlyList<string> Evidence, TimeSpan Range, string Source)
{
    /// <summary>Its memory over the range, a line per pod, for a chart.</summary>
    public IReadOnlyList<MetricSeries> Memory { get; init; } = [];

    /// <summary>Restarts seen in the range, across its pods.</summary>
    public int Restarts { get; init; }

    /// <summary>
    /// A memory limit the history supports, when it needs more: a quarter above its highest or its limit, whichever is
    /// more (it was killed at the limit, so it needed at least that; the last scrape before a kill is usually lower).
    /// </summary>
    public string? SuggestedLimit { get; init; }

    /// <summary>The runtime reports only the pod's memory (Docker Desktop), so it's all its containers together.</summary>
    public bool PodLevel { get; init; }
}

/// <summary>
/// Reads a container's memory and restarts from Prometheus (cAdvisor's working set, kube-state-metrics' restart
/// count), across the pods of its ReplicaSet (or StatefulSet...), cuts it into runs between kills, and says which
/// pattern they show. Over a range that suits how often it's killed: about four of its usual runs.
/// </summary>
public static class OomHistoryReader
{
    /// <summary>A run needs this many points to be read at all.</summary>
    public const int MinPoints = 6;

    public static readonly TimeSpan MinRange = TimeSpan.FromHours(1);
    public static readonly TimeSpan MaxRange = TimeSpan.FromDays(3);
    private const int PointsWanted = 600;

    private const double Mi = 1024 * 1024;

    /// <summary>How far back to look, and how finely: about four of its usual runs (pod age / restarts).</summary>
    public static (TimeSpan Range, TimeSpan Step) Window(KubeObject pod, string container, DateTimeOffset now)
    {
        var started = pod.GetTime("status", "startTime") ?? pod.GetTime("metadata", "creationTimestamp") ?? now - MinRange;
        var restarts = pod.GetArray("status", "containerStatuses").Concat(pod.GetArray("status", "initContainerStatuses"))
            .Where(s => s.TryGetProperty("name", out var n) && n.GetString() == container)
            .Select(s => s.TryGetProperty("restartCount", out var r) && r.TryGetInt32(out var count) ? count : 0)
            .FirstOrDefault();
        var age = now - started;
        var usualRun = restarts > 0 ? age / restarts : age;
        var range = TimeSpan.FromTicks(Math.Clamp((usualRun * 4).Ticks, MinRange.Ticks, MaxRange.Ticks));
        var step = TimeSpan.FromSeconds(Math.Max(15, Math.Ceiling(range.TotalSeconds / PointsWanted)));
        return (range, step);
    }

    /// <summary>Reads and classifies; a failure to ask Prometheus is a problem (for the diagnosis's gaps), not an exception.</summary>
    public static async Task<(OomHistory? History, string? Problem)> ReadAsync(IKubeApi api, PrometheusEndpoint endpoint, KubeObject pod, string container,
        IReadOnlyList<KubeObject> controllers, decimal? limit, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var (range, step) = Window(pod, container, now);

        // its replicas (the same spec), past ones included: more runs to judge by
        var owner = controllers.FirstOrDefault();
        var pattern = owner is { Kind: "ReplicaSet" or "StatefulSet" or "DaemonSet" or "Job" } && PrometheusMetrics.PodNamePattern(owner.Kind, owner.Name) is { } p
            ? p
            : pod.Name.Replace(".", "[.]", StringComparison.Ordinal);
        var selector = $"namespace=\"{PrometheusMetrics.Escape(pod.Namespace ?? "default")}\",pod=~\"{PrometheusMetrics.Escape(pattern)}\"";

        try
        {
            var memory = await PrometheusMetrics.RangeAsync(api, endpoint,
                $"max by (pod) (container_memory_working_set_bytes{{{selector},container=\"{PrometheusMetrics.Escape(container)}\"}})", now - range, now, step, cancellationToken);
            var podLevel = false;
            if (memory.Count == 0)
            {
                // where the runtime reports only pods' cgroups (Docker Desktop's cri-dockerd): the whole pod
                memory = await PrometheusMetrics.RangeAsync(api, endpoint,
                    $"max by (pod) (container_memory_working_set_bytes{{{selector},{PrometheusMetrics.PodCgroup}}})", now - range, now, step, cancellationToken);
                podLevel = true;
            }

            if (memory.Count == 0)
            {
                return (null, $"Prometheus ({endpoint}) has no memory history for it (cAdvisor's metrics aren't scraped, or it's newer than a scrape)");
            }

            var restarts = await PrometheusMetrics.RangeAsync(api, endpoint,
                $"max by (pod) (kube_pod_container_status_restarts_total{{{selector},container=\"{PrometheusMetrics.Escape(container)}\"}})", now - range, now, step, cancellationToken);

            return (Classify(memory, restarts, (double?)limit, range, step, endpoint.ToString()) with { PodLevel = podLevel }, null);
        }
        catch (KubeApiException e)
        {
            return (null, (int)e.StatusCode == 403
                ? $"not allowed to query Prometheus ({endpoint}) through the API server (it needs services/proxy)"
                : $"Prometheus ({endpoint}) didn't answer: {e.Message}");
        }
    }

    // ---------- runs ----------

    /// <summary>
    /// Under this, nothing's running: a pod waiting in CrashLoopBackOff (where only the pod's memory is reported, it
    /// reads about zero between restarts). Those readings aren't part of any run.
    /// </summary>
    public const double Idle = 2 * Mi;

    /// <summary>
    /// Cuts each pod's memory into runs at its restarts (where the restart count goes up; without kube-state-metrics,
    /// where memory falls to under half), and at gaps in the scrapes. Idle readings are left out.
    /// </summary>
    public static IReadOnlyList<MemoryRun> Runs(IReadOnlyList<MetricSeries> memory, IReadOnlyList<MetricSeries> restarts, double? limit, TimeSpan step)
    {
        var runs = new List<MemoryRun>();
        foreach (var series in memory)
        {
            var restartTimes = Increases(restarts.FirstOrDefault(r => r.Name == series.Name));
            var knowRestarts = restarts.Any(r => r.Name == series.Name);
            var current = new List<(DateTimeOffset Time, double Value)>();
            foreach (var point in series.Points.Where(p => p.Value >= Idle))
            {
                if (current.Count > 0)
                {
                    var previous = current[^1];
                    var restarted = knowRestarts
                        ? restartTimes.Any(t => t > previous.Time && t <= point.Time)
                        : point.Value < previous.Value * 0.5 && previous.Value >= (limit ?? previous.Value) * 0.5;
                    var gap = point.Time - previous.Time > step * 3;
                    if (restarted || gap)
                    {
                        runs.Add(new MemoryRun(series.Name, current, Killed: restarted));
                        current = [];
                    }
                }

                current.Add(point);
            }

            if (current.Count > 0)
            {
                // killed at the very end of the history (the count went up after the last point)
                runs.Add(new MemoryRun(series.Name, current, Killed: restartTimes.Any(t => t > current[^1].Time)));
            }
        }

        return runs;
    }

    private static List<DateTimeOffset> Increases(MetricSeries? counter)
    {
        var times = new List<DateTimeOffset>();
        if (counter is null)
        {
            return times;
        }

        for (var i = 1; i < counter.Points.Count; i++)
        {
            if (counter.Points[i].Value > counter.Points[i - 1].Value)
            {
                times.Add(counter.Points[i].Time);
            }
        }

        return times;
    }

    // ---------- what the runs show ----------

    private enum RunShape { NeedsMore, Leak, Spike, Other }

    private sealed record Shape(MemoryRun Run, RunShape Kind, double Slope, double Level, double Peak, double Median, TimeSpan Climb);

    public static OomHistory Classify(IReadOnlyList<MetricSeries> memory, IReadOnlyList<MetricSeries> restarts, double? limit, TimeSpan range, TimeSpan step, string source)
    {
        var runs = Runs(memory, restarts, limit, step);
        var restartCount = restarts.Sum(r => Increases(r).Count) is var counted && counted > 0 ? counted : runs.Count(r => r.Killed);
        OomHistory Result(MemoryPattern pattern, IReadOnlyList<string> evidence, string? suggested = null) =>
            new(pattern, evidence, range, source) { Memory = memory, Restarts = restartCount, SuggestedLimit = suggested };

        var readable = runs.Where(r => r.Points.Count >= MinPoints).Select(r => ShapeOf(r, limit)).ToList();

        // killed again and again, each time before running long enough for a few scrapes: how long it ran (not how
        // long between restarts, which CrashLoopBackOff stretches out to minutes) is what says it's at start
        if (restartCount >= 2 && readable.Count(r => r.Run.Killed) == 0)
        {
            var longest = runs.Count > 0 ? runs.Max(r => r.Duration) : TimeSpan.Zero;
            return Result(MemoryPattern.AtStart,
                [$"it was killed {restartCount} times in the last {Ago(range)}, each time within about {Ago(longest + step)} of starting: too soon for its memory to be recorded climbing (Prometheus records it every {Ago(step)})"]);
        }

        if (restartCount == 0)
        {
            return Result(MemoryPattern.Unclear, [$"it hasn't been restarted in the last {Ago(range)}, so there's no kill to look at"]);
        }

        if (readable.Count == 0)
        {
            return Result(MemoryPattern.Unclear, [$"its runs between kills are too short to read (fewer than {MinPoints} scrapes each)"]);
        }

        var killed = readable.Where(r => r.Run.Killed).ToList();
        var judged = killed.Count > 0 ? killed : readable; // the runs that ended in a kill say most about the kills

        // one pattern for most of the runs that show any, and those being most of the runs: a tie says nothing
        var shaped = judged.Where(r => r.Kind != RunShape.Other).ToList();
        RunShape? winner = shaped.Count * 2 < judged.Count
            ? null
            : shaped.GroupBy(r => r.Kind).FirstOrDefault(g => g.Count() * 2 > shaped.Count)?.Key;
        string Of(int n) => $"{n} of the {judged.Count} {(killed.Count > 0 ? "runs that ended in a kill" : "runs recorded")}";

        switch (winner)
        {
            case RunShape.NeedsMore:
            {
                var runsOfIt = judged.Where(r => r.Kind == RunShape.NeedsMore).ToList();
                var level = Median(runsOfIt.Select(r => r.Level));
                var peak = readable.Max(r => r.Peak);
                var climb = TimeSpan.FromTicks((long)Median(runsOfIt.Select(r => (double)r.Climb.Ticks)));
                var suggested = Math.Ceiling(Math.Max(peak * 1.25, (limit ?? 0) * 1.25) / (64 * Mi)) * 64;
                return Result(MemoryPattern.NeedsMore,
                [
                    $"it rises to about {Bytes(level)}{OfLimit(level, limit)} within {Ago(climb)} of starting and stays there ({Of(runsOfIt.Count)})",
                    $"its highest in the last {Ago(range)}: {Bytes(peak)}"
                ], $"{suggested:0}Mi");
            }

            case RunShape.Leak:
            {
                var runsOfIt = judged.Where(r => r.Kind == RunShape.Leak).ToList();
                var slope = Median(runsOfIt.Select(r => r.Slope));
                var lasts = TimeSpan.FromTicks((long)Median(runsOfIt.Select(r => (double)r.Run.Duration.Ticks)));
                var evidence = new List<string>
                {
                    $"it grows steadily, about {Bytes(slope)} an hour, from each start until it's killed, about {Ago(lasts)} later ({Of(runsOfIt.Count)})"
                };
                if (limit is { } l && slope > 0)
                {
                    evidence.Add($"twice the limit ({Bytes(2 * l)}) would last it about {Ago(TimeSpan.FromHours(l / slope) + lasts)} rather than {Ago(lasts)}: it would still be killed");
                }

                return Result(MemoryPattern.Leak, evidence);
            }

            case RunShape.Spike:
            {
                var runsOfIt = judged.Where(r => r.Kind == RunShape.Spike).ToList();
                var usual = Median(runsOfIt.Select(r => r.Median));
                return Result(MemoryPattern.Spike,
                [
                    $"it usually uses about {Bytes(usual)}{OfLimit(usual, limit)}, and was killed without climbing towards the limit first ({Of(runsOfIt.Count)})"
                ]);
            }

            default:
                return Result(MemoryPattern.Unclear,
                [
                    readable.Count < 2
                        ? $"only one run between kills was recorded in the last {Ago(range)}, and it doesn't show one pattern"
                        : $"its runs don't agree ({string.Join(", ", judged.GroupBy(r => r.Kind).Select(g => $"{g.Count()} {Describe(g.Key)}"))})"
                ]);
        }
    }

    private static string Describe(RunShape shape) => shape switch
    {
        RunShape.NeedsMore => "settled near the limit",
        RunShape.Leak => "climbed steadily",
        RunShape.Spike => "killed while low",
        _ => "with no clear shape"
    };

    private static Shape ShapeOf(MemoryRun run, double? limit)
    {
        var values = run.Points.Select(p => p.Value).ToList();
        var n = values.Count;
        var tail = Math.Max(1, n / 5);
        var first = values.Take(tail).Average();
        var last = values.Skip(n - tail).Average();
        var peak = values.Max();
        var median = Median(values);
        var scale = limit ?? peak;
        var (slope, r2) = Fit(run.Points);

        var secondHalf = values.Skip(n / 2).ToList();
        var level = Median(secondHalf);
        var mean = secondHalf.Average();
        var spread = mean > 0 ? Math.Sqrt(secondHalf.Sum(v => (v - mean) * (v - mean)) / secondHalf.Count) / mean : 0;
        var halfGrowth = secondHalf.Skip(secondHalf.Count - Math.Max(1, secondHalf.Count / 5)).Average() - secondHalf.Take(Math.Max(1, secondHalf.Count / 5)).Average();

        // how long it took to get within 10% of where it settles
        var climbTo = run.Points.FirstOrDefault(p => p.Value >= level * 0.9);
        var climb = climbTo.Time == default ? TimeSpan.Zero : climbTo.Time - run.Points[0].Time;

        RunShape kind;
        if (limit is { } l && level >= 0.75 * l && spread <= 0.08 && halfGrowth < 0.1 * l)
        {
            kind = RunShape.NeedsMore; // flat, and close to the limit
        }
        else if (r2 >= 0.7 && last - first >= 0.2 * scale && last >= 0.9 * peak)
        {
            kind = RunShape.Leak; // a straight climb, still climbing at the end
        }
        else if (limit is { } l2 && run.Killed && median <= 0.6 * l2 && last <= 0.7 * l2)
        {
            kind = RunShape.Spike; // killed while well under the limit, as far as the scrapes saw
        }
        else
        {
            kind = RunShape.Other;
        }

        return new Shape(run, kind, slope, level, peak, median, climb);
    }

    /// <summary>Least squares: bytes an hour, and how well a straight line fits (R², 0–1).</summary>
    private static (double Slope, double R2) Fit(IReadOnlyList<(DateTimeOffset Time, double Value)> points)
    {
        var t0 = points[0].Time;
        var xs = points.Select(p => (p.Time - t0).TotalHours).ToList();
        var ys = points.Select(p => p.Value).ToList();
        var mx = xs.Average();
        var my = ys.Average();
        var sxx = xs.Sum(x => (x - mx) * (x - mx));
        var sxy = xs.Zip(ys).Sum(p => (p.First - mx) * (p.Second - my));
        var syy = ys.Sum(y => (y - my) * (y - my));
        if (sxx == 0 || syy == 0)
        {
            return (0, 0);
        }

        var slope = sxy / sxx;
        return (slope, sxy * sxy / (sxx * syy));
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? 0 : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }

    private static string Bytes(double value) => ResourceMetrics.FormatMemory((decimal)Math.Max(0, value));

    private static string OfLimit(double value, double? limit) =>
        limit is > 0 ? $", {Math.Round(value / limit.Value * 100, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)}% of its {Bytes(limit.Value)} limit" : "";

    /// <summary>A span as it's written in the diagnosis: "45s", "12m", "3h 20m", "2d 4h".</summary>
    public static string Ago(TimeSpan span) =>
        span.TotalMinutes < 1 ? $"{Math.Max(1, (int)span.TotalSeconds)}s"
        : span.TotalHours < 1 ? $"{(int)span.TotalMinutes}m"
        : span.TotalDays < 1 ? (span.Minutes == 0 ? $"{(int)span.TotalHours}h" : $"{(int)span.TotalHours}h {span.Minutes}m")
        : span.Hours == 0 ? $"{(int)span.TotalDays}d" : $"{(int)span.TotalDays}d {span.Hours}h";
}
