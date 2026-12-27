using Bunit;
using KubeKeel.Clusters;
using KubeKeel.Resources;
using KubeKeel.Services;
using Microsoft.Extensions.DependencyInjection;

namespace KubeKeel.UI.Tests;

public class ClustersPageTests : UiTest
{
    private void UseKubeConfig(string path)
    {
        var clusters = new ClusterManager([path]);
        Services.AddSingleton<IClusterManager>(clusters);
        Services.AddSingleton<IApiDiscovery>(new ApiDiscovery(clusters));
        Services.AddSingleton<IResourceWatcherPool>(new ResourceWatcherPool(clusters));
        Services.AddScoped<AppCommands>();
    }

    [Fact]
    public void NoKubeConfig_OffersToAddACluster_OutsideTheGrid()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"kubekeel-missing-{Guid.NewGuid():N}", "config");
        UseKubeConfig(missing);

        var cut = Render<Components.Pages.Clusters>();

        // in the grid it would be a table cell, one row high, which cuts it off
        Assert.Empty(cut.FindAll(".fluent-data-grid"));
        var empty = cut.Find(".clusters-empty");
        Assert.Contains("No clusters yet.", empty.TextContent);
        Assert.Contains(missing, empty.TextContent);
        Assert.Contains("Add cluster…", empty.QuerySelector("fluent-button")!.TextContent);
    }

    [Fact]
    public void WithAContext_ShowsTheGrid()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """
                apiVersion: v1
                kind: Config
                clusters:
                - name: c
                  cluster: { server: "https://127.0.0.1:1" }
                users:
                - name: u
                  user: { token: t }
                contexts:
                - name: shop
                  context: { cluster: c, user: u }
                """);
            UseKubeConfig(file);

            var cut = Render<Components.Pages.Clusters>();

            Assert.NotEmpty(cut.FindAll(".fluent-data-grid"));
            Assert.Empty(cut.FindAll(".clusters-empty"));
            Assert.Contains("shop", cut.Markup);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
