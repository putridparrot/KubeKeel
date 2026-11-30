using Bunit;
using KubeKeel.Components.Controls;
using KubeKeel.Metrics;

namespace KubeKeel.UI.Tests;

public class TimeChartTests : UiTest
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);

    private static MetricSeries Series(string name, params double[] values) =>
        new(name, values.Select((v, i) => (T0.AddMinutes(i), v)).ToList());

    [Fact]
    public void DrawsALinePerSeries_WithALegend_LevelsAndATable()
    {
        var chart = new MetricChart("CPU", MetricUnit.Cores, [Series("app", 0.1, 0.2, 0.3), Series("proxy", 0.01, 0.02, 0.03)], [("Limit", 0.5)]);

        var cut = Render<TimeChart>(p => p.Add(c => c.Chart, chart));

        Assert.Equal(2, cut.FindAll("path.tc-line").Count);
        Assert.Single(cut.FindAll("line.tc-level"));
        var legend = cut.Find(".tc-legend").TextContent;
        Assert.Contains("app", legend);
        Assert.Contains("300m", legend); // the latest value, as Kubernetes writes it
        Assert.Contains("Limit", legend);
        Assert.Equal(3, cut.FindAll(".tc-table tbody tr").Count);
        Assert.Contains("peak 300m", cut.Find("svg").GetAttribute("aria-label"));
    }

    [Fact]
    public void Hovering_ShowsEverySeriesAtThatTime()
    {
        var chart = new MetricChart("Memory", MetricUnit.Bytes, [Series("app", 100e6, 200e6), Series("proxy", 10e6, 20e6)], []);
        var cut = Render<TimeChart>(p => p.Add(c => c.Chart, chart));

        cut.FindAll("rect.tc-hit")[1].MouseEnter();

        var tip = cut.Find(".tc-tip").TextContent;
        Assert.Contains("190.7 MiB", tip);
        Assert.Contains("19.1 MiB", tip);
        Assert.Single(cut.FindAll("line.tc-cross"));
    }

    [Fact]
    public void MoreThanEightSeries_FoldIntoOther()
    {
        var series = Enumerable.Range(1, 10).Select(i => Series($"c{i}", i, i)).ToList();

        var cut = Render<TimeChart>(p => p.Add(c => c.Chart, new MetricChart("CPU", MetricUnit.Cores, series, [])));

        Assert.Equal(8, cut.FindAll("path.tc-line").Count);
        Assert.Contains("Other", cut.Find(".tc-legend").TextContent);
    }

    [Fact]
    public void AGapInTheData_BreaksTheLine()
    {
        var points = new List<(DateTimeOffset, double)> { (T0, 1), (T0.AddMinutes(1), 1), (T0.AddMinutes(10), 1), (T0.AddMinutes(11), 1) };

        var cut = Render<TimeChart>(p => p.Add(c => c.Chart, new MetricChart("CPU", MetricUnit.Cores, [new MetricSeries("app", points)], [])));

        Assert.Equal(2, cut.Find("path.tc-line").GetAttribute("d")!.Count(c => c == 'M'));
    }
}
