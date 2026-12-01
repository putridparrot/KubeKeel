using KubeKeel.Clusters;
using KubeKeel.Settings;

namespace KubeKeel.Core.Tests;

public class FavouritesTests
{
    [Fact]
    public void ObjectPath_OpensItsListWithItSelected() =>
        Assert.Equal("/r/apps/v1/deployments?select=shop%2Fweb", Favourites.ObjectPath("/r/apps/v1/deployments", "shop/web"));

    [Fact]
    public void Pinning_IsOncePerClusterAndPath()
    {
        var web = new Favourite("dev", "/r/apps/v1/deployments?select=shop%2Fweb", "web", "Deployment");

        var once = Favourites.Pin([], web);
        var twice = Favourites.Pin(once, web with { Title = "renamed" });
        var inProd = Favourites.Pin(twice, web with { Context = "prod" });

        Assert.Single(twice);
        Assert.Equal("web", twice[0].Title); // the first pin stands
        Assert.Equal(2, inProd.Count);       // the same object in another cluster is its own pin
        Assert.True(Favourites.IsPinned(inProd, "prod", web.Path));
    }

    [Fact]
    public void Unpinning_TakesJustThatOne()
    {
        IReadOnlyList<Favourite> pins = [new("dev", "/overview", "Overview"), new("dev", "/r/core/v1/pods/", "Pods", "list"), new("prod", "/overview", "Overview")];

        var left = Favourites.Unpin(pins, "dev", "/r/core/v1/pods"); // a trailing / is the same list

        Assert.Equal([pins[0], pins[2]], left);
    }

    [Fact]
    public void TheOldestGo_PastTheLimit()
    {
        IReadOnlyList<Favourite> pins = [];
        for (var i = 0; i <= Favourites.Max; i++)
        {
            pins = Favourites.Pin(pins, new Favourite("dev", $"/p{i}", $"p{i}"));
        }

        Assert.Equal(Favourites.Max, pins.Count);
        Assert.Equal("p1", pins[0].Title);
    }

    [Fact]
    public void Pins_FollowARenamedCluster_AndGoWithARemovedOne()
    {
        var settings = new AppSettings { Favourites = [new("dev", "/overview", "Overview"), new("prod", "/helm", "Helm Releases")] };

        Assert.Equal(["staging", "prod"], ClusterCatalog.Moved(settings, "dev", "staging").Favourites.Select(f => f.Context));
        Assert.Equal(["prod"], ClusterCatalog.Forgotten(settings, "dev").Favourites.Select(f => f.Context));
    }

    [Fact]
    public void Pins_AreSaved()
    {
        var path = Path.Combine(Path.GetTempPath(), "KubeKeel-tests", Guid.NewGuid().ToString("N"), "settings.json");
        try
        {
            new SettingsService(path).Update(s => s with { Favourites = [new("dev", "/overview", "Overview", null)] });

            Assert.Equal([new Favourite("dev", "/overview", "Overview")], new SettingsService(path).Current.Favourites);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }
}
