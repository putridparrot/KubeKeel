using KubeKeel.Clusters;
using KubeKeel.Settings;

namespace KubeKeel.Core.Tests;

public class ClusterCatalogTests
{
    private sealed class Setup : IDisposable
    {
        public TempKubeConfig Temp { get; } = new();
        public string UserConfig { get; }
        public string Folder { get; }
        public ClusterManager Clusters { get; }
        public SettingsService Settings { get; } = new();
        public ClusterCatalog Catalog { get; }

        public Setup()
        {
            UserConfig = Temp.Write("config", TempKubeConfig.SingleContext("mine", "mine-cluster", "mine-user"));
            Folder = Path.Combine(Temp.Directory, "kubeconfigs");
            Clusters = new ClusterManager([UserConfig], kubeConfigFolder: Folder);
            Catalog = new ClusterCatalog(Clusters, new KubeConfigEditor(Folder, Path.Combine(Temp.Directory, "backups")), Settings);
        }

        public KubeContext Context(string name) => Clusters.Contexts.Single(c => c.Name == name);

        public void Dispose()
        {
            Clusters.Dispose();
            Temp.Dispose();
        }
    }

    [Fact]
    public void Add_SavesInTheFolder_AndTheContextAppears()
    {
        using var s = new Setup();
        var before = File.ReadAllText(s.UserConfig);

        var added = s.Catalog.Add(TempKubeConfig.SingleContext("dev", "dev-cluster", "dev-user"));

        Assert.Equal(["dev"], added);
        Assert.True(s.Catalog.IsAddedInApp(s.Context("dev")));
        Assert.False(s.Catalog.IsAddedInApp(s.Context("mine")));
        Assert.Contains(s.Clusters.KubeConfigPaths, p => p.StartsWith(s.Folder, StringComparison.OrdinalIgnoreCase));
        Assert.Equal([s.UserConfig], s.Clusters.UserKubeConfigPaths);
        Assert.Equal(before, File.ReadAllText(s.UserConfig));
    }

    [Fact]
    public void Add_RenamesAClusterWhoseNameIsTaken_SoTheUsersOwnIsNotReplaced()
    {
        using var s = new Setup();

        s.Catalog.Add(TempKubeConfig.SingleContext("dev", "mine-cluster", "dev-user", server: "https://10.0.0.1:6443"));

        Assert.Equal("https://127.0.0.1:1", s.Context("mine").Server);
        Assert.Equal("https://10.0.0.1:6443", s.Context("dev").Server);
    }

    [Fact]
    public void Preview_SeesClashesWithExistingContexts()
    {
        using var s = new Setup();

        var preview = s.Catalog.Preview(TempKubeConfig.SingleContext("mine", "c", "u"));

        Assert.Equal(["mine"], preview.Clashes);
    }

    [Fact]
    public void RemovingFromTheUsersKubeconfig_OnlyHidesIt()
    {
        using var s = new Setup();
        var before = File.ReadAllText(s.UserConfig);

        var change = s.Catalog.Remove(s.Context("mine"));

        Assert.True(s.Catalog.IsHidden("mine"));
        Assert.DoesNotContain(s.Catalog.Visible, c => c.Name == "mine");
        Assert.Contains(s.Clusters.Contexts, c => c.Name == "mine");
        Assert.Equal(before, File.ReadAllText(s.UserConfig));

        change.Undo();
        Assert.False(s.Catalog.IsHidden("mine"));
    }

    [Fact]
    public void RenamingFromTheUsersKubeconfig_IsADisplayNameOnly()
    {
        using var s = new Setup();
        var before = File.ReadAllText(s.UserConfig);

        var change = s.Catalog.Rename(s.Context("mine"), "Production");

        Assert.Equal("Production", s.Catalog.DisplayName("mine"));
        Assert.Contains(s.Clusters.Contexts, c => c.Name == "mine");
        Assert.Equal(before, File.ReadAllText(s.UserConfig));

        change.Undo();
        Assert.Equal("mine", s.Catalog.DisplayName("mine"));

        s.Catalog.Rename(s.Context("mine"), "Production");
        s.Catalog.Rename(s.Context("mine"), "");
        Assert.Equal("mine", s.Catalog.DisplayName("mine"));
    }

    [Fact]
    public void RenamingAnAddedCluster_RenamesIt_AndCarriesItsSettings()
    {
        using var s = new Setup();
        s.Catalog.Add(TempKubeConfig.SingleContext("dev", "dev-cluster", "dev-user"));
        s.Settings.Update(x => x with
        {
            ProtectedContexts = ["dev"],
            Namespaces = new Dictionary<string, string> { ["dev"] = "apps" },
            LastContext = "dev"
        });

        var change = s.Catalog.Rename(s.Context("dev"), "staging");

        Assert.DoesNotContain(s.Clusters.Contexts, c => c.Name == "dev");
        Assert.Contains(s.Clusters.Contexts, c => c.Name == "staging");
        Assert.Equal(["staging"], s.Settings.Current.ProtectedContexts);
        Assert.Equal("apps", s.Settings.Current.Namespaces["staging"]);
        Assert.Equal("staging", s.Settings.Current.LastContext);

        change.Undo();
        Assert.Contains(s.Clusters.Contexts, c => c.Name == "dev");
        Assert.Equal(["dev"], s.Settings.Current.ProtectedContexts);
    }

    [Fact]
    public void RenamingAnAddedCluster_ToANameInUse_IsRefused()
    {
        using var s = new Setup();
        s.Catalog.Add(TempKubeConfig.SingleContext("dev", "dev-cluster", "dev-user"));

        Assert.Throws<InvalidOperationException>(() => s.Catalog.Rename(s.Context("dev"), "mine"));
    }

    [Fact]
    public void RemovingAnAddedCluster_DeletesIt_ForgetsItsSettings_AndUndoBringsItBack()
    {
        using var s = new Setup();
        s.Catalog.Add(TempKubeConfig.SingleContext("dev", "dev-cluster", "dev-user"));
        s.Settings.Update(x => x with { ProtectedContexts = ["dev"] });

        var change = s.Catalog.Remove(s.Context("dev"));

        Assert.DoesNotContain(s.Clusters.Contexts, c => c.Name == "dev");
        Assert.Empty(s.Settings.Current.ProtectedContexts);
        Assert.Empty(Directory.GetFiles(s.Folder, "*.yaml"));

        change.Undo();
        Assert.Contains(s.Clusters.Contexts, c => c.Name == "dev");
        Assert.Equal(["dev"], s.Settings.Current.ProtectedContexts);
    }
}
