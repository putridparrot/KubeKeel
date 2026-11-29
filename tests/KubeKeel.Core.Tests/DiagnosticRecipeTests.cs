using System.Text.Json;
using KubeKeel.Diagnostics;

namespace KubeKeel.Core.Tests;

public class DiagnosticRecipeTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private const string Minimal = """
        id: node
        name: Node.js
        container:
          image: node:22-slim
        actions:
          - id: report
            name: Diagnostic report
            exec: node -e "process.kill({pid}, 'SIGUSR2')"
        """;

    [Fact]
    public void BuiltIns_Load_AndAreValid()
    {
        var result = DiagnosticRecipes.Load(userFolder: null);

        Assert.Empty(result.Errors);
        Assert.Equal(["dotnet", "java", "python"], result.Recipes.Select(r => r.Id));

        var dotnet = result.Recipes[0];
        Assert.Equal("mcr.microsoft.com/dotnet/monitor:9", dotnet.Container.Image);
        Assert.Contains("http://127.0.0.1:52323", dotnet.Container.Args!); // localhost only
        Assert.All(dotnet.Actions, a => Assert.NotNull(a.Run.Http));       // the image has no shell
        Assert.Contains(dotnet.Actions, a => a is { Id: "dump", Output: RecipeOutput.File, Warning: not null });

        var java = result.Recipes[1];
        Assert.Equal("target", java.Container.RunAsUser); // jcmd only attaches as the JVM's user
        Assert.Empty(java.Container.Capabilities);         // so it works under Pod Security "baseline"
        Assert.Contains(java.Actions, a => a is { Id: "heapdump", Output: RecipeOutput.File, Warning: not null });

        var python = result.Recipes[2];
        Assert.Equal(["SYS_PTRACE"], python.Container.Capabilities);
        Assert.NotNull(python.Setup);
        Assert.Contains(python.Actions, a => a.Run.File == "/tmp/profile.json");
    }

    // the docs' annotated Format example is the built-in Java recipe: it mustn't drift from what actually ships
    [Fact]
    public void TheDocsJavaExample_IsTheBuiltInJavaRecipe()
    {
        var docs = DocsExamples().Single(r => r.Id == "java");
        var builtIn = DiagnosticRecipes.Load(null).Recipes.Single(r => r.Id == "java");

        Assert.Equal(JsonSerializer.Serialize(builtIn with { Source = "" }), JsonSerializer.Serialize(docs with { Source = "" }));
    }

    private static List<DiagnosticRecipe> DocsExamples()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "docs", "diagnostics-recipes.md")))
        {
            folder = folder.Parent;
        }

        Assert.NotNull(folder);
        var markdown = File.ReadAllText(Path.Combine(folder.FullName, "docs", "diagnostics-recipes.md")).ReplaceLineEndings("\n");
        return System.Text.RegularExpressions.Regex.Matches(markdown, "```yaml\n(.*?)```", System.Text.RegularExpressions.RegexOptions.Singleline)
            .Select(m => DiagnosticRecipes.Parse(m.Groups[1].Value, "docs"))
            .ToList();
    }

    [Fact]
    public void UserRecipes_AreAdded_ReplaceABuiltInWithTheSameId_AndBadOnesAreReported()
    {
        using var temp = new TempKubeConfig();
        File.WriteAllText(Path.Combine(temp.Directory, "node.yaml"), Minimal);
        File.WriteAllText(Path.Combine(temp.Directory, "python.yaml"), Minimal.Replace("id: node", "id: python").Replace("Node.js", "My Python"));
        File.WriteAllText(Path.Combine(temp.Directory, "broken.yaml"), "id: x\nname: X\n");

        var result = DiagnosticRecipes.Load(temp.Directory);

        Assert.Equal(["dotnet", "java", "node", "python"], result.Recipes.Select(r => r.Id).Order());
        Assert.Equal("My Python", result.Recipes.Single(r => r.Id == "python").Name);
        Assert.Contains(Path.Combine(temp.Directory, "node.yaml"), result.Recipes.Select(r => r.Source));
        var error = Assert.Single(result.Errors);
        Assert.StartsWith("broken.yaml: container:", error);
    }

    [Theory]
    [InlineData("id: a\nname: A\ncontainer: { image: i }\nactions:\n  - { id: x, name: X }", "either http")]
    [InlineData("id: a\nname: A\ncontainer: { image: i }\nactions:\n  - { id: x, name: X, exec: e, http: { port: 1, path: / } }", "either http")]
    [InlineData("id: a\nname: A\ncontainer: { image: i }\nactions:\n  - { id: x, name: X, http: { port: nope, path: / } }", "port")]
    [InlineData("id: a\nname: A\ncontainer: { image: i }\nactions:\n  - { id: x, name: X, exec: e, output: printed }", "output")]
    [InlineData("id: a\nname: A\ncontainer: { image: i }\nactions:\n  - { id: x, name: X, exec: e }\n  - { id: x, name: Y, exec: e }", "two actions")]
    public void InvalidRecipes_SayWhatsWrong(string yaml, string expected) =>
        Assert.Contains(expected, Assert.Throws<FormatException>(() => DiagnosticRecipes.Parse(yaml, "test")).Message);

    // the examples in docs/diagnostics-recipes.md are recipes people will copy: they must parse
    [Fact]
    public void TheDocsExamples_AreValidRecipes()
    {
        var examples = DocsExamples();

        Assert.Equal(["java", "node"], examples.Select(r => r.Id));
        Assert.Contains(examples[0].Actions, a => a is { Id: "heapdump", Output: RecipeOutput.File, Run.File: "/proc/{pid}/root/tmp/kubekeel.hprof" });
    }

    [Fact]
    public void ContainerName_IsPerRecipeAndTarget_AndAValidName()
    {
        var recipe = DiagnosticRecipes.Parse(Minimal, "test");

        Assert.Equal("kubekeel-node-app", DiagnosticSession.ContainerName(recipe, "app"));
        var name = DiagnosticSession.ContainerName(recipe, "a_very_long_container_name_that_keeps_going_and_going_past_sixty_three");
        Assert.True(name.Length <= 63);
        Assert.Matches("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$", name);
    }

    [Fact]
    public void User_ComesFromTheTargetContainer_ThenThePod_ThenTheRecipesDefault()
    {
        var recipe = DiagnosticRecipes.Load(null).Recipes.Single(r => r.Id == "dotnet"); // runAsUser: target, defaultUser: 1654

        Assert.Equal(1000, DiagnosticSession.ResolveUser(recipe, Json("""
            {"spec":{"securityContext":{"runAsUser":2000},"containers":[{"name":"app","securityContext":{"runAsUser":1000}}]}}
            """), "app"));
        Assert.Equal(2000, DiagnosticSession.ResolveUser(recipe, Json("""{"spec":{"securityContext":{"runAsUser":2000},"containers":[{"name":"app"}]}}"""), "app"));
        Assert.Equal(1654, DiagnosticSession.ResolveUser(recipe, Json("""{"spec":{"containers":[{"name":"app"}]}}"""), "app"));

        var python = DiagnosticRecipes.Load(null).Recipes.Single(r => r.Id == "python"); // runAsUser: "0"
        Assert.Equal(0, DiagnosticSession.ResolveUser(python, Json("""{"spec":{"securityContext":{"runAsUser":2000}}}"""), "app"));
    }

    [Fact]
    public void Patch_UsesTheImagesEntrypointWithArgs_OrAKeepAliveShell()
    {
        var recipes = DiagnosticRecipes.Load(null).Recipes;

        var dotnet = Json(DiagnosticSession.EphemeralPatch(recipes.Single(r => r.Id == "dotnet"), "kubekeel-dotnet-app", "app", 1654))
            .GetProperty("spec").GetProperty("ephemeralContainers")[0];
        Assert.False(dotnet.TryGetProperty("command", out _));                   // dotnet-monitor's own entrypoint
        Assert.Equal("collect", dotnet.GetProperty("args")[0].GetString());
        Assert.Equal("app", dotnet.GetProperty("targetContainerName").GetString());
        Assert.Equal(1654, dotnet.GetProperty("securityContext").GetProperty("runAsUser").GetInt64());
        Assert.Contains(dotnet.GetProperty("env").EnumerateArray(), e => e.GetProperty("name").GetString() == "TMPDIR");

        var python = Json(DiagnosticSession.EphemeralPatch(recipes.Single(r => r.Id == "python"), "kubekeel-python-app", "app", 0))
            .GetProperty("spec").GetProperty("ephemeralContainers")[0];
        Assert.Equal("sh", python.GetProperty("command")[0].GetString());        // kept alive for execs
        Assert.Equal("SYS_PTRACE", python.GetProperty("securityContext").GetProperty("capabilities").GetProperty("add")[0].GetString());
    }

    [Fact]
    public void Placeholders_AreFilledIn() =>
        Assert.Equal("py-spy dump --pid 7 > web-1-shop-20250102-030405.txt",
            DiagnosticSession.Expand("py-spy dump --pid {pid} > {pod}-{namespace}-{time}.txt", "7", "web-1", "shop",
                new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero)));

    [Fact]
    public void Metrics_ShowEachCountersLatestValue_ByProvider()
    {
        var text = string.Join("\n",
            """{"provider":"System.Runtime","displayName":"CPU Usage","unit":"%","value":1.5}""",
            """{"provider":"System.Runtime","displayName":"GC Heap Size","unit":"MB","value":24.18}""",
            """{"provider":"System.Runtime","displayName":"CPU Usage","unit":"%","value":2.56}""",
            """{"provider":"Microsoft.AspNetCore.Hosting","displayName":"Request Rate","unit":"count","value":12}""");

        var table = DiagnosticText.Format(text, RecipeFormat.Metrics);

        Assert.Contains("System.Runtime", table);
        Assert.Matches(@"CPU Usage\s+2\.56 %", table);
        Assert.DoesNotContain("1.50", table);
        Assert.Matches(@"Request Rate\s+12 count", table);
    }

    [Fact]
    public void Metrics_AsJsonTextSequences_AreRead()
    {
        // dotnet-monitor's livemetrics is application/json-seq: an RS (0x1E) before each record
        var text = "\u001e{\"provider\":\"System.Runtime\",\"displayName\":\"CPU Usage\",\"unit\":\"%\",\"value\":3}\n" +
                   "\u001e{\"provider\":\"System.Runtime\",\"displayName\":\"Working Set\",\"unit\":\"MB\",\"value\":103.68}\n";

        var table = DiagnosticText.Format(text, RecipeFormat.Metrics);

        Assert.Matches(@"CPU Usage\s+3 %", table);
        Assert.Matches(@"Working Set\s+103\.68 MB", table);
    }

    [Fact]
    public void Logs_AreOneLineEach_WithExceptions()
    {
        var text = """
            {"Timestamp":"2025-01-01T12:00:01.234Z","LogLevel":"Error","Category":"Shop.Orders","Message":"Order 4 failed","Exception":"System.Exception: boom"}
            {"Timestamp":"2025-01-01T12:00:02Z","LogLevel":"Information","Category":"Shop.Orders","Message":"Order 5 placed"}
            """;

        var lines = DiagnosticText.Format(text, RecipeFormat.Logs).Split('\n');

        Assert.EndsWith("Error Shop.Orders: Order 4 failed", lines[0]);
        Assert.Equal("System.Exception: boom", lines[1]);
        Assert.EndsWith("Information Shop.Orders: Order 5 placed", lines[2]);
    }

    [Fact]
    public void Json_ObjectOfValues_IsSortedKeyValueLines_AndBadJsonIsShownAsIs()
    {
        Assert.Equal("A     1\nPATH  /bin", DiagnosticText.Format("""{"PATH":"/bin","A":"1"}""", RecipeFormat.Json));
        Assert.Equal("not json", DiagnosticText.Format("not json", RecipeFormat.Json));
    }
}
