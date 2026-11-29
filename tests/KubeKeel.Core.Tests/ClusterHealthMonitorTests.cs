using System.Net;
using KubeKeel.Api;
using KubeKeel.Clusters;
using static KubeKeel.Core.Tests.FakeKubeApi;

namespace KubeKeel.Core.Tests;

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
        // the check runs on a background thread: held until the test has seen the state before it (on a fast machine
        // an instant answer could otherwise land first, which made this flaky)
        using var answer = new ManualResetEventSlim();
        var api = new FakeKubeApi
        {
            OnGet = _ =>
            {
                answer.Wait(TimeSpan.FromSeconds(10));
                return Json("""{"gitVersion":"v1.30.0"}""");
            }
        };
        await using var monitor = new ClusterHealthMonitor(_ => api);

        monitor.Watch("dev");
        Assert.Equal(("dev", ClusterHealthState.Unknown), (monitor.Current.Context, monitor.Current.State));

        answer.Set(); // straight away: no waiting for the first interval
        await Eventually.TrueAsync(() => monitor.Current.State == ClusterHealthState.Connected);

        monitor.Watch(null);
        Assert.Equal(ClusterHealth.None, monitor.Current);
    }
}
