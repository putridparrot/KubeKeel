using System.Text.Json.Nodes;
using KubeKeel.Editing;

namespace KubeKeel.Diagnostics;

/// <summary>
/// A runtime's diagnostics, as data: the debug container to add to a running pod (beside the app's container), how
/// to check it can see the app, and what it can collect. Built-in recipes (.NET, Python, Java) are embedded; anyone can
/// add more as .yaml files in <c>~/.kubekeel/diagnostics</c>, in the same format (docs/diagnostics-recipes.md).
/// </summary>
public sealed record DiagnosticRecipe
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;

    /// <summary>Where it came from: "built-in", or the file's path.</summary>
    public string Source { get; init; } = "built-in";

    /// <summary>When to suggest it for a container (any one is enough); every recipe can be picked regardless.</summary>
    public RecipeHints Hints { get; init; } = new();

    public required RecipeContainer Container { get; init; }

    /// <summary>A shell command run once in the debug container after it starts (e.g. install a tool), before the check.</summary>
    public string? Setup { get; init; }

    /// <summary>A shell command printing the app's process id as the debug container sees it; without one, 1.</summary>
    public string? Pid { get; init; }

    /// <summary>Proves the debug container can see the app; its failure message is shown.</summary>
    public RecipeStep? Check { get; init; }

    public IReadOnlyList<RecipeAction> Actions { get; init; } = [];
}

public sealed record RecipeHints
{
    /// <summary>Substrings of the container's image (e.g. "mcr.microsoft.com/dotnet/").</summary>
    public IReadOnlyList<string> Images { get; init; } = [];

    /// <summary>Prefixes of environment variable names set in the pod spec (e.g. "DOTNET_").</summary>
    public IReadOnlyList<string> Env { get; init; } = [];

    /// <summary>Substrings of the container's command or args (e.g. "python").</summary>
    public IReadOnlyList<string> Commands { get; init; } = [];
}

public sealed record RecipeContainer
{
    public required string Image { get; init; }

    /// <summary>The container's command; without one, a keep-alive shell loop (unless <see cref="Args"/> are given, which go to the image's own entrypoint).</summary>
    public IReadOnlyList<string>? Command { get; init; }

    public IReadOnlyList<string>? Args { get; init; }

    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();

    /// <summary>"target": the app container's runAsUser (else the pod's, else <see cref="DefaultUser"/>); or a number.</summary>
    public string RunAsUser { get; init; } = "target";

    /// <summary>The user when the app's isn't in the spec (it's often the image's USER, which the spec doesn't show).</summary>
    public long? DefaultUser { get; init; }

    /// <summary>Linux capabilities to add (e.g. SYS_PTRACE for py-spy); Pod Security "baseline" refuses most.</summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];
}

/// <summary>Something to run: an HTTP GET on a port in the pod (through a tunnel, so it can listen on localhost), or a shell command in the debug container.</summary>
public sealed record RecipeStep
{
    public RecipeHttp? Http { get; init; }

    /// <summary>A shell command (sh -c) in the debug container. Placeholders: {pid}, {pod}, {namespace}, {time}.</summary>
    public string? Exec { get; init; }

    /// <summary>With <see cref="Exec"/>: the file it writes (in the debug container); without one, its output is the result.</summary>
    public string? File { get; init; }
}

public sealed record RecipeHttp(int Port, string Path, string? Accept = null);

public enum RecipeOutput
{
    /// <summary>Shown in the app (and can be copied or saved).</summary>
    Text,

    /// <summary>Saved to a file the user picks (dumps, traces): streamed, never held in memory.</summary>
    File
}

/// <summary>How to show text output: as it is, or tidied (metrics as a table, logs as lines, JSON indented).</summary>
public enum RecipeFormat { Raw, Json, Metrics, Logs }

public sealed record RecipeAction
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = string.Empty;
    public required RecipeStep Run { get; init; }
    public RecipeOutput Output { get; init; } = RecipeOutput.Text;
    public RecipeFormat Format { get; init; } = RecipeFormat.Raw;

    /// <summary>The suggested file name; placeholders {pod}, {namespace}, {time}.</summary>
    public string? SaveAs { get; init; }

    /// <summary>Shown before it runs, e.g. "the app pauses while the dump is written", "includes secrets".</summary>
    public string? Warning { get; init; }
}

/// <summary>Reads recipes from YAML: the built-in ones, and the user's (~/.kubekeel/diagnostics/*.yaml).</summary>
public static class DiagnosticRecipes
{
    private const string Prefix = "KubeKeel.Diagnostics.";

    public sealed record LoadResult(IReadOnlyList<DiagnosticRecipe> Recipes, IReadOnlyList<string> Errors);

    /// <summary>The built-in recipes, then the user's (a user recipe with a built-in's id replaces it).</summary>
    public static LoadResult Load(string? userFolder)
    {
        var errors = new List<string>();
        var recipes = new List<DiagnosticRecipe>();

        var assembly = typeof(DiagnosticRecipes).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            recipes.Add(Parse(reader.ReadToEnd(), "built-in"));
        }

        if (userFolder is not null && Directory.Exists(userFolder))
        {
            foreach (var file in Directory.EnumerateFiles(userFolder, "*.yaml").Concat(Directory.EnumerateFiles(userFolder, "*.yml")).Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var recipe = Parse(File.ReadAllText(file), file);
                    recipes.RemoveAll(r => r.Id == recipe.Id);
                    recipes.Add(recipe);
                }
                catch (Exception e) when (e is FormatException or YamlParseException or IOException or InvalidOperationException)
                {
                    errors.Add($"{Path.GetFileName(file)}: {e.Message}");
                }
            }
        }

        return new LoadResult(recipes, errors);
    }

    /// <exception cref="FormatException">Something required is missing or of the wrong type.</exception>
    public static DiagnosticRecipe Parse(string yaml, string source)
    {
        var root = YamlJson.ParseSingle(yaml) as JsonObject ?? throw new FormatException("a recipe is a YAML mapping (id:, name:, container:, actions:)");
        var container = root["container"] as JsonObject ?? throw new FormatException("container: is required (image:, and optionally command/args/env/runAsUser/capabilities)");

        var actions = (root["actions"] as JsonArray ?? throw new FormatException("actions: is required (a list)"))
            .Select((node, i) => ParseAction(node as JsonObject ?? throw new FormatException($"actions[{i}] must be a mapping"), i))
            .ToList();

        var ids = actions.GroupBy(a => a.Id).FirstOrDefault(g => g.Count() > 1);
        if (ids is not null)
        {
            throw new FormatException($"two actions have the id '{ids.Key}'");
        }

        return new DiagnosticRecipe
        {
            Id = Required(root, "id"),
            Name = Required(root, "name"),
            Description = String(root, "description") ?? string.Empty,
            Source = source,
            Hints = root["hints"] is JsonObject hints
                ? new RecipeHints { Images = Strings(hints, "images"), Env = Strings(hints, "env"), Commands = Strings(hints, "commands") }
                : new RecipeHints(),
            Container = new RecipeContainer
            {
                Image = Required(container, "image"),
                Command = container["command"] is null ? null : Strings(container, "command"),
                Args = container["args"] is null ? null : Strings(container, "args"),
                Env = container["env"] is JsonObject env
                    ? env.ToDictionary(p => p.Key, p => p.Value?.ToString() ?? string.Empty)
                    : new Dictionary<string, string>(),
                RunAsUser = container["runAsUser"]?.ToString() ?? "target",
                DefaultUser = container["defaultUser"] is { } user && long.TryParse(user.ToString(), out var uid) ? uid : null,
                Capabilities = Strings(container, "capabilities")
            },
            Setup = String(root, "setup"),
            Pid = String(root, "pid"),
            Check = root["check"] is JsonObject check ? ParseStep(check, "check") : null,
            Actions = actions
        };
    }

    private static RecipeAction ParseAction(JsonObject node, int index)
    {
        var id = Required(node, "id");
        return new RecipeAction
        {
            Id = id,
            Name = Required(node, "name"),
            Description = String(node, "description") ?? string.Empty,
            Run = ParseStep(node, $"actions[{index}] ({id})"),
            Output = Enum(node, "output", RecipeOutput.Text),
            Format = Enum(node, "format", RecipeFormat.Raw),
            SaveAs = String(node, "saveAs"),
            Warning = String(node, "warning")
        };
    }

    private static RecipeStep ParseStep(JsonObject node, string where)
    {
        RecipeHttp? http = null;
        if (node["http"] is JsonObject h)
        {
            if (!int.TryParse(h["port"]?.ToString(), out var port) || port is < 1 or > 65535)
            {
                throw new FormatException($"{where}: http.port must be a port number");
            }

            http = new RecipeHttp(port, Required(h, "path"), String(h, "accept"));
        }

        var exec = String(node, "exec");
        if ((http is null) == (exec is null))
        {
            throw new FormatException($"{where}: give either http: (port, path) or exec: (a shell command)");
        }

        return new RecipeStep { Http = http, Exec = exec, File = String(node, "file") };
    }

    private static string Required(JsonObject node, string key) =>
        String(node, key) ?? throw new FormatException($"{key}: is required");

    private static string? String(JsonObject node, string key) =>
        node[key] is { } value && value.ToString() is { Length: > 0 } text ? text : null;

    private static IReadOnlyList<string> Strings(JsonObject node, string key) => node[key] switch
    {
        null => [],
        JsonArray array => array.Select(v => v?.ToString() ?? string.Empty).ToList(),
        var single => [single.ToString()]
    };

    private static T Enum<T>(JsonObject node, string key, T fallback) where T : struct, Enum =>
        String(node, key) is { } text
            ? System.Enum.TryParse<T>(text, ignoreCase: true, out var value) ? value : throw new FormatException($"{key}: must be one of {string.Join(", ", System.Enum.GetNames<T>()).ToLowerInvariant()}")
            : fallback;
}
