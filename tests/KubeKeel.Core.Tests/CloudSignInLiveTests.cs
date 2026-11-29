using KubeKeel.Clusters;
using KubeKeel.Resources;
using Xunit.Abstractions;

namespace KubeKeel.Core.Tests;

/// <summary>
/// Signs in to a real cluster the way the app does (credential plugins included: kubelogin, aws eks get-token...)
/// and reads from it. Read-only. Skipped unless KUBEKEEL_LIVE_CONTEXT names a kubeconfig context, e.g.
/// <c>$env:KUBEKEEL_LIVE_CONTEXT="my-aks"; dotnet test --filter CloudSignIn</c>. For a sign-in that fails (an expired
/// az login), the output shows the message the app would show.
/// </summary>
public class CloudSignInLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task SignsIn_AndReads()
    {
        if (Environment.GetEnvironmentVariable("KUBEKEEL_LIVE_CONTEXT") is not { Length: > 0 } context)
        {
            return;
        }

        using var manager = new ClusterManager();
        var started = DateTime.UtcNow;
        try
        {
            var api = manager.GetConnection(context).Api;
            var version = await api.GetAsync("/version");
            output.WriteLine($"connected in {(DateTime.UtcNow - started).TotalSeconds:0.0}s: Kubernetes {version.GetProperty("gitVersion")}");

            var discovery = await new ApiDiscovery(_ => api).GetAsync(context);
            output.WriteLine($"{discovery.Types.Count} resource types ({discovery.Errors.Count} groups unreadable)");

            var namespaces = await api.GetAsync("/api/v1/namespaces?limit=500");
            output.WriteLine($"{namespaces.GetProperty("items").GetArrayLength()} namespaces");

            // the second request reuses the token (no new sign-in)
            started = DateTime.UtcNow;
            await api.GetAsync("/version");
            output.WriteLine($"second request: {(DateTime.UtcNow - started).TotalMilliseconds:0}ms");
        }
        catch (Exception e)
        {
            output.WriteLine($"the app would show: {e.Message}");
            throw;
        }
    }
}
