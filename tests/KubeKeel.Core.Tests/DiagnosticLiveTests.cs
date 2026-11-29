using KubeKeel.Clusters;
using KubeKeel.Diagnostics;
using KubeKeel.Streaming;

namespace KubeKeel.Core.Tests;

/// <summary>
/// The built-in .NET recipe against a real cluster: skipped unless KUBEKEEL_LIVE_DOTNET names a context and a pod with
/// a .NET app in a container called "app", e.g. KUBEKEEL_LIVE_DOTNET=docker-desktop/kubekeel-spike/aspnetapp-xxxx.
/// It adds an ephemeral container to that pod (which can't be removed), so point it at a throwaway one.
/// </summary>
public class DiagnosticLiveTests
{
    private static (string Context, string Namespace, string Pod)? Target =>
        Environment.GetEnvironmentVariable("KUBEKEEL_LIVE_DOTNET")?.Split('/') is [var context, var ns, var pod] ? (context, ns, pod) : null;

    [Fact]
    public async Task DotnetRecipe_AttachesToARunningApp_AndCollects()
    {
        if (Target is not var (context, ns, pod))
        {
            return; // not configured: nothing to run against
        }

        using var manager = new ClusterManager();
        var connection = manager.GetConnection(context);
        var recipe = DiagnosticRecipes.Load(null).Recipes.Single(r => r.Id == "dotnet");
        var progress = new List<string>();

        var session = await DiagnosticSession.StartAsync(connection.Api, connection.PodStreams(), ns, pod, "app", recipe,
            new Progress<string>(progress.Add), cancellationToken: new CancellationTokenSource(TimeSpan.FromMinutes(3)).Token);

        var raw = await session.RunTextAsync(recipe.Actions.Single(a => a.Id == "counters"));
        var counters = DiagnosticText.Format(raw, RecipeFormat.Metrics);
        Assert.True(counters.Contains("System.Runtime"), $"counters:\n{counters}\n--- raw ({raw.Length} chars):\n{raw[..Math.Min(600, raw.Length)]}");

        using var gcdump = new MemoryStream();
        await session.RunToStreamAsync(recipe.Actions.Single(a => a.Id == "gcdump"), gcdump);
        Assert.True(gcdump.Length > 10_000, $"gcdump was {gcdump.Length} bytes");

        // a second session finds the same container rather than adding another
        var again = await DiagnosticSession.StartAsync(connection.Api, connection.PodStreams(), ns, pod, "app", recipe);
        Assert.True(again.Reused);
    }

    /// <summary>The built-in Java recipe (KUBEKEEL_LIVE_JAVA=context/namespace/pod, the JVM in a container called "app").</summary>
    [Fact]
    public async Task JavaRecipe_AttachesToARunningJvm_AndCollects()
    {
        if (Environment.GetEnvironmentVariable("KUBEKEEL_LIVE_JAVA")?.Split('/') is not [var context, var ns, var pod])
        {
            return;
        }

        var recipe = DiagnosticRecipes.Load(null).Recipes.Single(r => r.Id == "java");

        using var manager = new ClusterManager();
        var connection = manager.GetConnection(context);
        var session = await DiagnosticSession.StartAsync(connection.Api, connection.PodStreams(), ns, pod, "app", recipe,
            cancellationToken: new CancellationTokenSource(TimeSpan.FromMinutes(4)).Token);

        Assert.Contains("Full thread dump", await session.RunTextAsync(recipe.Actions.Single(a => a.Id == "threads")));

        // twice: jcmd won't overwrite an existing dump, so the recipe must clear the last one
        for (var i = 0; i < 2; i++)
        {
            using var heap = new MemoryStream();
            await session.RunToStreamAsync(recipe.Actions.Single(a => a.Id == "heapdump"), heap);
            Assert.StartsWith("JAVA PROFILE", System.Text.Encoding.ASCII.GetString(heap.ToArray(), 0, 12)); // the .hprof header
        }
    }

    /// <summary>As above for Python (KUBEKEEL_LIVE_PYTHON=context/namespace/pod, the app in a container called "app").</summary>
    [Fact]
    public async Task PythonRecipe_SetsUp_FindsTheProcess_AndCopiesAFileOut()
    {
        if (Environment.GetEnvironmentVariable("KUBEKEEL_LIVE_PYTHON")?.Split('/') is not [var context, var ns, var pod])
        {
            return;
        }

        using var manager = new ClusterManager();
        var connection = manager.GetConnection(context);
        var recipe = DiagnosticRecipes.Load(null).Recipes.Single(r => r.Id == "python");

        var session = await DiagnosticSession.StartAsync(connection.Api, connection.PodStreams(), ns, pod, "app", recipe,
            cancellationToken: new CancellationTokenSource(TimeSpan.FromMinutes(4)).Token);

        var stacks = await session.RunTextAsync(recipe.Actions.Single(a => a.Id == "dump"));
        Assert.Contains("Thread", stacks);
        Assert.Contains("MainThread", stacks);

        using var profile = new MemoryStream();
        await session.RunToStreamAsync(recipe.Actions.Single(a => a.Id == "profile"), profile); // 30s of sampling
        Assert.Contains("speedscope", System.Text.Encoding.UTF8.GetString(profile.ToArray()));
    }
}
