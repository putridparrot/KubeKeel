using System.Net;
using KubePilot.Api;
using KubePilot.Clusters;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class ClusterHealthMonitorTests
{
    [Fact]
    public async Task Check_ReadsTheServerVersion()
    {
        var api = new FakeKubeApi { OnGet = _ => Json("""{"major":"1","minor":"31","gitVersion":"v1.31.2"}""") };

        var health = await ClusterHealthMonitor.CheckAsync(api, "dev");

        Assert.Equal((ClusterHealthState.Connected, "v1.31.2"), (health.State, health.Version));
        Assert.Equal("/version", api.Gets.Single());
        Assert.NotNull(health.Latency);
    }

    [Fact]
    public async Task Check_Failure_IsUnreachable_AndKeepsTheLastVersion()
    {
        var api = new FakeKubeApi { OnGet = _ => throw new KubeApiException(HttpStatusCode.ServiceUnavailable, "connection refused") };

        var health = await ClusterHealthMonitor.CheckAsync(api, "dev", lastVersion: "v1.31.2");

        Assert.Equal((ClusterHealthState.Unreachable, "v1.31.2", "connection refused"), (health.State, health.Version, health.Error));
    }

    [Fact]
    public async Task Watch_ChecksStraightAway_AndStopsOnNull()
    {
        var api = new FakeKubeApi { OnGet = _ => Json("""{"gitVersion":"v1.30.0"}""") };
        await using var monitor = new ClusterHealthMonitor(_ => api);

        monitor.Watch("dev");
        Assert.Equal(("dev", ClusterHealthState.Unknown), (monitor.Current.Context, monitor.Current.State));
        await Eventually.TrueAsync(() => monitor.Current.State == ClusterHealthState.Connected);

        monitor.Watch(null);
        Assert.Equal(ClusterHealth.None, monitor.Current);
    }
}
