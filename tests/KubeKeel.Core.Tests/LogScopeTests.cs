using KubeKeel.Clusters;
using KubeKeel.Logs;
using KubeKeel.Settings;

namespace KubeKeel.Core.Tests;

public class LogScopeTests
{
    [Fact]
    public void Normalise_DropsRepeatsAndNamespacesCoveredByAllNamespaces()
    {
        var scopes = LogScope.Normalise(
        [
            new("dev", "apps"),
            new("tst", "apps"),
            new("dev", "apps"),
            new("tst", null),
            new("prd", "apps"),
        ]);

        Assert.Equal([new LogScope("dev", "apps"), new LogScope("tst", null), new LogScope("prd", "apps")], scopes);
    }

    [Fact]
    public void Contains_MatchesTheContextAndNamespace()
    {
        Assert.True(new LogScope("dev", "apps").Contains("dev", "apps"));
        Assert.False(new LogScope("dev", "apps").Contains("dev", "other"));
        Assert.False(new LogScope("dev", "apps").Contains("tst", "apps"));
        Assert.True(new LogScope("dev", null).Contains("dev", "anything"));
    }

    [Fact]
    public void Label_NamesAllNamespaces()
    {
        Assert.Equal("dev / apps", new LogScope("dev", "apps").Label);
        Assert.Equal("dev / all namespaces", new LogScope("dev", null).Label);
    }

    [Fact]
    public void AreRemembered_InTheSettingsFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "KubeKeel-tests", Guid.NewGuid().ToString("N"), "settings.json");
        try
        {
            new SettingsService(path).Update(s => s with { LogScopes = [new("dev", "apps"), new("tst", null)] });

            Assert.Equal([new LogScope("dev", "apps"), new LogScope("tst", null)], new SettingsService(path).Current.LogScopes);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void FollowAContextThatIsRenamed_AndGoWhenItIsRemoved()
    {
        var settings = new AppSettings { LogScopes = [new("dev", "apps"), new("tst", "apps")] };

        Assert.Equal([new LogScope("staging", "apps"), new LogScope("tst", "apps")], ClusterCatalog.Moved(settings, "dev", "staging").LogScopes);
        Assert.Equal([new LogScope("tst", "apps")], ClusterCatalog.Forgotten(settings, "dev").LogScopes);
    }
}
