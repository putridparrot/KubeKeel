using KubeKeel.Utils;

namespace KubeKeel.Core.Tests;

public class GridWidthsTests
{
    [Fact]
    public void ShortValues_TheTitleSetsTheMinimum()
    {
        Assert.Equal("minmax(97px, 1fr)", GridWidths.Track("Ready", ["1/1", "0/1"])); // 5 × 7.5 + 60
    }

    [Fact]
    public void LongerValues_SetTheMinimum_IgnoringTheOddLongOne()
    {
        var values = Enumerable.Repeat("CrashLoopBackOff", 19).Append(new string('x', 200)); // 1 in 20 is very long
        Assert.Equal("minmax(148px, 1fr)", GridWidths.Track("Status", values)); // 16 × 7.5 + 28
    }

    [Fact]
    public void Minimums_AreCapped_AndTheWideColumnGetsTwiceTheShare()
    {
        Assert.Equal("minmax(220px, 1fr)", GridWidths.Track("Message", Enumerable.Repeat(new string('m', 100), 5)));
        Assert.Equal("minmax(320px, 2fr)", GridWidths.Track("Name", Enumerable.Repeat(new string('n', 100), 5), wide: true));
    }

    [Fact]
    public void Longest_FitsTheLongestValue_ForADropDown_UpToTheWideCap()
    {
        // a drop-down is as wide as its widest option: the odd long one counts
        var values = Enumerable.Repeat("default", 19).Append(new string('x', 30));
        Assert.Equal("minmax(253px, 1fr)", GridWidths.Track("Namespace", values, longest: true)); // 30 × 7.5 + 28
        Assert.Equal("minmax(320px, 1fr)", GridWidths.Track("Namespace", [new string('x', 100)], longest: true));
    }

    [Fact]
    public void NoValues_UsesTheTitle_AndTemplateSkipsHiddenColumns()
    {
        Assert.Equal("minmax(82px, 1fr)", GridWidths.Track("Age", []));
        Assert.Equal("34px minmax(82px, 1fr)", GridWidths.Template("34px", null, GridWidths.Track("Age", [])));
    }
}
