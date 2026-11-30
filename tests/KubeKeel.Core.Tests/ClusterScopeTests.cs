using KubeKeel.Clusters;
using KubeKeel.Logs;
using KubeKeel.Settings;

namespace KubeKeel.Core.Tests;

public class ClusterScopeTests
{
    [Fact]
    public void Normalise_DropsRepeatsAndNamespacesCoveredByAllNamespaces()
    {
        var scopes = ClusterScope.Normalise(
        [
            new("dev", "apps"),
            new("tst", "apps"),
            new("dev", "apps"),
            new("tst", null),
            new("prd", "apps"),
        ]);

        Assert.Equal([new ClusterScope("dev", "apps"), new ClusterScope("tst", null), new ClusterScope("prd", "apps")], scopes);
    }

    [Fact]
    public void Contains_MatchesTheContextAndNamespace()
    {
        Assert.True(new ClusterScope("dev", "apps").Contains("dev", "apps"));
        Assert.False(new ClusterScope("dev", "apps").Contains("dev", "other"));
        Assert.False(new ClusterScope("dev", "apps").Contains("tst", "apps"));
        Assert.True(new ClusterScope("dev", null).Contains("dev", "anything"));
    }

    [Fact]
    public void Label_NamesAllNamespaces()
    {
        Assert.Equal("dev / apps", new ClusterScope("dev", "apps").Label);
        Assert.Equal("dev / all namespaces", new ClusterScope("dev", null).Label);
    }

    [Fact]
    public void Resolve_IsTheHeadersWhenNothingIsPicked()
    {
        Assert.Equal([new ClusterScope("dev", "apps")], ClusterScope.Resolve([], "dev", "apps", ["dev"]));
        Assert.Equal([new ClusterScope("dev", null)], ClusterScope.Resolve([], "dev", "", ["dev"]));
        Assert.Empty(ClusterScope.Resolve([], null, null, ["dev"]));
    }

    [Fact]
    public void Resolve_IsThePicked_LessContextsThatHaveGone()
    {
        var picked = new[] { new ClusterScope("dev", "apps"), new ClusterScope("gone", "apps"), new ClusterScope("tst", "apps") };

        Assert.Equal([new ClusterScope("dev", "apps"), new ClusterScope("tst", "apps")], ClusterScope.Resolve(picked, "dev", "other", ["dev", "tst"]));
        Assert.Empty(ClusterScope.Resolve([new ClusterScope("gone", null)], "dev", null, ["dev"]));
    }

    [Fact]
    public void ForClusterWide_IsOnePerContext_InOrder()
    {
        var scopes = new[] { new ClusterScope("tst", "apps"), new ClusterScope("dev", "apps"), new ClusterScope("tst", "web") };

        Assert.Equal([new ClusterScope("tst", null), new ClusterScope("dev", null)], ClusterScope.ForClusterWide(scopes));
    }

    [Fact]
    public void AreRemembered_InTheSettingsFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "KubeKeel-tests", Guid.NewGuid().ToString("N"), "settings.json");
        try
        {
            new SettingsService(path).Update(s => s with { LogScopes = [new("dev", "apps"), new("tst", null)] });

            Assert.Equal([new ClusterScope("dev", "apps"), new ClusterScope("tst", null)], new SettingsService(path).Current.LogScopes);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void FollowAContextThatIsRenamed_AndGoWhenItIsRemoved()
    {
        var settings = new AppSettings
        {
            LogScopes = [new("dev", "apps"), new("tst", "apps")],
            ListScopes = [new("dev", null), new("tst", "apps")]
        };

        Assert.Equal([new ClusterScope("staging", "apps"), new ClusterScope("tst", "apps")], ClusterCatalog.Moved(settings, "dev", "staging").LogScopes);
        Assert.Equal([new ClusterScope("tst", "apps")], ClusterCatalog.Forgotten(settings, "dev").LogScopes);
        Assert.Equal([new ClusterScope("staging", null), new ClusterScope("tst", "apps")], ClusterCatalog.Moved(settings, "dev", "staging").ListScopes);
        Assert.Equal([new ClusterScope("tst", "apps")], ClusterCatalog.Forgotten(settings, "dev").ListScopes);
    }
}
