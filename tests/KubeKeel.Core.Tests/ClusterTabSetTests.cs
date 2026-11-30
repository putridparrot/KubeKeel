using KubeKeel.Clusters;

namespace KubeKeel.Core.Tests;

public class ClusterTabSetTests
{
    private static readonly string[] Contexts = ["dev", "tst", "prod"];

    [Fact]
    public void Restore_WithNothingSaved_IsOneTabOnTheCurrentContext()
    {
        var set = ClusterTabSet.Restore([], 0, "dev", Contexts);

        Assert.Equal([new ClusterTab("dev")], set.Tabs);
        Assert.Equal(0, set.Active);
    }

    [Fact]
    public void Restore_DropsTabsOfContextsThatHaveGone_AndKeepsTheIndexInRange()
    {
        var set = ClusterTabSet.Restore([new("dev", "/overview"), new("gone", "/helm"), new("tst", "/logs")], 2, "tst", Contexts);

        Assert.Equal(["dev", "tst"], set.Tabs.Select(t => t.Context));
        Assert.Equal(1, set.Active);
        Assert.Equal("/logs", set.Current.Path);
    }

    [Fact]
    public void Restore_FollowsTheContextTheAppOpenedOn()
    {
        // saved showing dev, but the app opened on tst (which has a tab): that tab shows
        Assert.Equal(1, ClusterTabSet.Restore([new("dev"), new("tst")], 0, "tst", Contexts).Active);

        // no tab on it: the showing tab takes it
        var set = ClusterTabSet.Restore([new("dev", "/overview"), new("tst")], 0, "prod", Contexts);
        Assert.Equal(["prod", "tst"], set.Tabs.Select(t => t.Context));
    }

    [Fact]
    public void TheShowingTab_FollowsThePageAndTheClusterSwitchedTo()
    {
        var set = new ClusterTabSet([new("dev", "/overview"), new("tst", "/helm")], 0)
            .WithPath("/r/apps/v1/deployments")
            .WithContext("prod");

        Assert.Equal(new ClusterTab("prod", "/r/apps/v1/deployments"), set.Tabs[0]);
        Assert.Equal(new ClusterTab("tst", "/helm"), set.Tabs[1]); // the other tab keeps its own
    }

    [Fact]
    public void Open_PutsANewTabAfterTheShowingOne_AndShowsIt()
    {
        var set = new ClusterTabSet([new("dev"), new("tst")], 0).Open("prod", "/overview");

        Assert.Equal(["dev", "prod", "tst"], set.Tabs.Select(t => t.Context));
        Assert.Equal(1, set.Active);
    }

    [Theory]
    [InlineData(1, 1, new[] { "a", "c", "d" }, 1)] // closing the showing tab shows the next
    [InlineData(3, 3, new[] { "a", "b", "c" }, 2)] // the last one: shows the one before
    [InlineData(0, 2, new[] { "b", "c", "d" }, 1)] // one before the showing tab: it keeps showing
    [InlineData(3, 1, new[] { "a", "b", "c" }, 1)] // one after: no change
    public void Close_KeepsSomethingSensibleShowing(int close, int active, string[] left, int nowActive)
    {
        var set = new ClusterTabSet([new("a"), new("b"), new("c"), new("d")], active).Close(close);

        Assert.Equal(left, set.Tabs.Select(t => t.Context));
        Assert.Equal(nowActive, set.Active);
    }

    [Fact]
    public void TheLastTab_CannotBeClosed()
    {
        var set = new ClusterTabSet([new("dev")], 0);

        Assert.Same(set, set.Close(0));
    }

    [Fact]
    public void NoChange_IsTheSameSet()
    {
        var set = new ClusterTabSet([new("dev", "/overview")], 0);

        Assert.Equal(set, set.WithPath("/overview").WithContext("dev"));
        Assert.Equal(set, new ClusterTabSet([new("dev", "/overview")], 0)); // by content, not by list
    }
}
