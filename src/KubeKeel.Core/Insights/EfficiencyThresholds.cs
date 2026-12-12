using System.Text.Json.Serialization;

namespace KubeKeel.Insights;

/// <summary>
/// When the efficiency rules speak up, and what they suggest (Settings → Insights). Whole numbers, so they read and
/// edit plainly in the settings file; <see cref="Normalized"/> keeps a hand-edited one within sense.
/// </summary>
public sealed record EfficiencyThresholds
{
    /// <summary>How far back use is read from Prometheus (days).</summary>
    public int HistoryDays { get; init; } = 7;

    /// <summary>Less history than this and a workload's use isn't judged (hours): a day covers a daily peak.</summary>
    public int MinimumHistoryHours { get; init; } = 24;

    /// <summary>A suggested CPU request: the 95th percentile of its use plus this (percent).</summary>
    public int CpuHeadroomPercent { get; init; } = 25;

    /// <summary>A suggested memory request: the most it used plus this (percent); memory can't be taken back without a kill.</summary>
    public int MemoryHeadroomPercent { get; init; } = 20;

    /// <summary>Reported only if the suggested request is at least this much lower than the request (percent).</summary>
    public int MinimumReductionPercent { get; init; } = 50;

    /// <summary>Not worth a rollout for less CPU than this back per replica (millicores).</summary>
    public int MinimumCpuSavingMillicores { get; init; } = 100;

    /// <summary>Not worth a rollout for less memory than this back per replica (MiB).</summary>
    public int MinimumMemorySavingMi { get; init; } = 128;

    /// <summary>Throttled in this share of the periods it ran in, its CPU limit is holding it back (percent).</summary>
    public int ThrottledPercent { get; init; } = 25;

    /// <summary>A throttled container's suggested CPU limit: at least its limit plus this (percent), or its busiest plus the CPU headroom.</summary>
    public int ThrottleLimitIncreasePercent { get; init; } = 50;

    /// <summary>How far back throttling is read (hours): recent, so a limit raised today stops being reported soon.</summary>
    public int ThrottleWindowHours { get; init; } = 24;

    /// <summary>The ranges each setting may take (the settings page offers these too).</summary>
    public static class Limits
    {
        public const int MaxHistoryDays = 30;
        public const int MaxHeadroomPercent = 200;
        public const int MaxThrottleWindowHours = 168;
        public const int MaxLimitIncreasePercent = 400;
    }

    /// <summary>Each value within its range (the file may be hand-edited): the minimum history no longer than the history.</summary>
    public EfficiencyThresholds Normalized()
    {
        var days = Math.Clamp(HistoryDays, 1, Limits.MaxHistoryDays);
        return new EfficiencyThresholds
        {
            HistoryDays = days,
            MinimumHistoryHours = Math.Clamp(MinimumHistoryHours, 1, days * 24),
            CpuHeadroomPercent = Math.Clamp(CpuHeadroomPercent, 0, Limits.MaxHeadroomPercent),
            MemoryHeadroomPercent = Math.Clamp(MemoryHeadroomPercent, 0, Limits.MaxHeadroomPercent),
            MinimumReductionPercent = Math.Clamp(MinimumReductionPercent, 1, 99),
            MinimumCpuSavingMillicores = Math.Clamp(MinimumCpuSavingMillicores, 0, 100_000),
            MinimumMemorySavingMi = Math.Clamp(MinimumMemorySavingMi, 0, 1_048_576),
            ThrottledPercent = Math.Clamp(ThrottledPercent, 1, 100),
            ThrottleLimitIncreasePercent = Math.Clamp(ThrottleLimitIncreasePercent, 1, Limits.MaxLimitIncreasePercent),
            ThrottleWindowHours = Math.Clamp(ThrottleWindowHours, 1, Limits.MaxThrottleWindowHours)
        };
    }

    [JsonIgnore] public TimeSpan History => TimeSpan.FromDays(HistoryDays);
    [JsonIgnore] public TimeSpan MinimumHistory => TimeSpan.FromHours(MinimumHistoryHours);
    [JsonIgnore] public TimeSpan ThrottleWindow => TimeSpan.FromHours(ThrottleWindowHours);
    [JsonIgnore] public decimal CpuHeadroom => 1 + CpuHeadroomPercent / 100m;
    [JsonIgnore] public decimal MemoryHeadroom => 1 + MemoryHeadroomPercent / 100m;

    /// <summary>The most a suggested request may be, as a share of the request, to be reported (0.5: at least halved).</summary>
    [JsonIgnore] public decimal MostOfRequest => 1 - MinimumReductionPercent / 100m;

    [JsonIgnore] public decimal MinimumCpuSaving => MinimumCpuSavingMillicores / 1000m;
    [JsonIgnore] public decimal MinimumMemorySaving => MinimumMemorySavingMi * 1024m * 1024m;
    [JsonIgnore] public double Throttled => ThrottledPercent / 100.0;
    [JsonIgnore] public decimal ThrottleLimitIncrease => 1 + ThrottleLimitIncreasePercent / 100m;
}
