using System.Text.Json.Nodes;
using KubeKeel.Editing;

namespace KubeKeel.Insights;

public enum InsightSeverity { Info, Warning, Critical }

public enum InsightCategory { Health, Resources, Reliability, Security, Efficiency }

/// <summary>What a rule's paths start from.</summary>
public enum InsightTarget
{
    /// <summary>The object itself (any kind).</summary>
    Object,

    /// <summary>
    /// The pod spec: a Pod's spec, or the pod template in a Deployment, StatefulSet, DaemonSet, ReplicaSet, Job or
    /// CronJob. In a cluster scan, objects run by a controller (a Deployment's pods) are reported on that controller.
    /// </summary>
    PodSpec
}

/// <summary>
/// Something worth knowing about an object, as data: which kinds it looks at, a condition over their fields, and
/// what to tell the user (and why, and how to fix it). Built-in rules are embedded; anyone can add more as .yaml
/// files in <c>~/.kubekeel/insights</c>, in the same format (docs/insights-rules.md). A few built-ins that need to
/// look across objects (is there a PodDisruptionBudget for this Deployment?) name an <see cref="Analyzer"/> in code.
/// </summary>
public sealed record InsightRule
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public InsightCategory Category { get; init; } = InsightCategory.Health;
    public InsightSeverity Severity { get; init; } = InsightSeverity.Warning;

    /// <summary>Kinds it applies to (e.g. "Deployment"); for <see cref="InsightTarget.PodSpec"/>, every kind with a pod spec unless given.</summary>
    public IReadOnlyList<string> Kinds { get; init; } = [];

    public InsightTarget Target { get; init; } = InsightTarget.Object;

    /// <summary>Paths to a list (e.g. <c>containers[*]</c>): the condition is checked, and reported, for each item.</summary>
    public IReadOnlyList<string> Each { get; init; } = [];

    public InsightCondition? When { get; init; }

    /// <summary>Values shown with a finding besides the ones the condition looked at (e.g. a condition's message).</summary>
    public IReadOnlyList<string> Show { get; init; } = [];

    /// <summary>One line per finding; <c>{path}</c> placeholders are filled in from the item (or <c>{$.path}</c> from the target).</summary>
    public required string Message { get; init; }

    /// <summary>Why it matters.</summary>
    public string Why { get; init; } = string.Empty;

    /// <summary>What to do about it (may include a YAML snippet).</summary>
    public string Fix { get; init; } = string.Empty;

    /// <summary>A change that fixes a finding, offered as a button (previewed, and confirmed, first).</summary>
    public InsightAutofix? Autofix { get; init; }

    /// <summary>A built-in check in code (cross-object, or needing metrics) instead of <see cref="When"/>.</summary>
    public string? Analyzer { get; init; }

    /// <summary>A user file can turn a built-in off by giving its id with <c>disabled: true</c>.</summary>
    public bool Disabled { get; init; }

    /// <summary>Where it came from: "built-in", or the file's path.</summary>
    public string Source { get; init; } = "built-in";

    public bool IsBuiltIn => Source == "built-in";

    /// <summary>The rule's own YAML, as written in its file (see <see cref="InsightRuleText"/>); null if it couldn't be cut out.</summary>
    public string? Yaml { get; init; }

    public static readonly IReadOnlyList<string> PodSpecKinds = ["Pod", "Deployment", "StatefulSet", "DaemonSet", "ReplicaSet", "Job", "CronJob"];

    /// <summary>The kinds it looks at.</summary>
    public IReadOnlyList<string> AppliesTo => Kinds.Count > 0 ? Kinds : Target == InsightTarget.PodSpec ? PodSpecKinds : [];
}

/// <summary>
/// How to fix a finding: either a <see cref="Patch"/> merged into the object (for a podSpec rule, into its pod
/// template), or a new object to <see cref="Create"/> (opened in Apply YAML to review). Both are YAML in which
/// <c>{path}</c> is filled in from the finding (as in a message) and <c>{{name}}</c> from <see cref="Ask"/>.
/// </summary>
public sealed record InsightAutofix
{
    public string? Patch { get; init; }
    public string? Create { get; init; }

    /// <summary>
    /// <c>on: controller</c>: the patch (written against the pod spec) goes to the Deployment, StatefulSet... running
    /// the finding's pod, since the pod itself can't be changed. For rules reported on Pods (killed for memory).
    /// </summary>
    public bool OnController { get; init; }

    /// <summary>Values asked for first (a memory limit, a replica count).</summary>
    public IReadOnlyList<FixInput> Ask { get; init; } = [];

    /// <summary>What could go wrong; shown before it's applied.</summary>
    public string? Warning { get; init; }

    /// <summary>A one-line name for the button's tooltip and the preview (e.g. "Set allowPrivilegeEscalation: false").</summary>
    public string? Title { get; init; }
}

/// <param name="Default">A starting value; <c>{path|fallback}</c> placeholders are filled in from the finding.</param>
public sealed record FixInput(string Name, string Label, string? Default);

/// <summary>A condition over an object's fields: one test on a path, or all/any/not of others.</summary>
public abstract record InsightCondition;

public sealed record AllCondition(IReadOnlyList<InsightCondition> Conditions) : InsightCondition;

public sealed record AnyCondition(IReadOnlyList<InsightCondition> Conditions) : InsightCondition;

public sealed record NotCondition(InsightCondition Condition) : InsightCondition;

/// <param name="Path">
/// A path from the current item (or the object/pod spec when there's no <c>each</c>): <c>a.b</c>, <c>a[*].b</c>,
/// <c>a[?(@.type=='Ready')].status</c>. <c>$.</c> starts from the target (the pod spec), <c>$object.</c> from the object.
/// </param>
public sealed record TestCondition(string Path, TestOp Op, IReadOnlyList<string> Values) : InsightCondition;

public enum TestOp
{
    /// <summary>Values: "true" (there's a value) or "false" (there isn't).</summary>
    Exists,
    Equals,
    NotEquals,
    In,
    NotIn,
    Matches,
    NotMatches,
    Above,
    Below,
    AtLeast,
    AtMost,

    /// <summary>A list (or any of the values found) has one of these.</summary>
    ContainsAny,

    /// <summary>A timestamp more than this long ago ("5m", "2h", "1d").</summary>
    OlderThan
}

/// <summary>Reads rules from YAML: the built-in ones, and the user's (~/.kubekeel/insights/*.yaml).</summary>
public static class InsightRules
{
    private const string Prefix = "KubeKeel.Insights.";

    public sealed record LoadResult(IReadOnlyList<InsightRule> Rules, IReadOnlyList<string> Errors);

    private static readonly Dictionary<string, TestOp> Ops = new(StringComparer.OrdinalIgnoreCase)
    {
        ["exists"] = TestOp.Exists, ["equals"] = TestOp.Equals, ["notEquals"] = TestOp.NotEquals, ["in"] = TestOp.In,
        ["notIn"] = TestOp.NotIn, ["matches"] = TestOp.Matches, ["notMatches"] = TestOp.NotMatches, ["above"] = TestOp.Above,
        ["below"] = TestOp.Below, ["atLeast"] = TestOp.AtLeast, ["atMost"] = TestOp.AtMost, ["containsAny"] = TestOp.ContainsAny,
        ["olderThan"] = TestOp.OlderThan
    };

    /// <summary>
    /// The built-in rules, then the user's: a user rule with a built-in's id replaces it (or, with
    /// <c>disabled: true</c>, turns it off). Disabled rules are left out.
    /// </summary>
    public static LoadResult Load(string? userFolder)
    {
        var errors = new List<string>();
        var rules = new List<InsightRule>();

        var assembly = typeof(InsightRules).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            rules.AddRange(Parse(reader.ReadToEnd(), "built-in"));
        }

        if (userFolder is not null && Directory.Exists(userFolder))
        {
            foreach (var file in Directory.EnumerateFiles(userFolder, "*.yaml").Concat(Directory.EnumerateFiles(userFolder, "*.yml")).Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    foreach (var rule in Parse(File.ReadAllText(file), file))
                    {
                        rules.RemoveAll(r => r.Id == rule.Id);
                        rules.Add(rule);
                    }
                }
                catch (Exception e) when (e is FormatException or YamlParseException or IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    errors.Add($"{Path.GetFileName(file)}: {e.Message}");
                }
            }
        }

        return new LoadResult(rules.Where(r => !r.Disabled).ToList(), errors);
    }

    /// <summary>A file holds one rule, or several under <c>rules:</c>.</summary>
    /// <exception cref="FormatException">Something required is missing or of the wrong type.</exception>
    public static IReadOnlyList<InsightRule> Parse(string yaml, string source)
    {
        var root = YamlJson.ParseSingle(yaml) as JsonObject ?? throw new FormatException("a rule file is a YAML mapping (a rule, or rules: [...])");
        var nodes = root["rules"] is JsonArray list ? list.ToList() : [root];

        var rules = nodes.Select((node, i) =>
        {
            var rule = node as JsonObject ?? throw new FormatException($"rules[{i}] must be a mapping");
            try
            {
                return ParseRule(rule, source);
            }
            catch (FormatException e)
            {
                throw new FormatException($"{(String(rule, "id") is { } id ? $"rule '{id}'" : $"rules[{i}]")}: {e.Message}", e);
            }
        }).ToList();

        var duplicate = rules.GroupBy(r => r.Id).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new FormatException($"two rules have the id '{duplicate.Key}'");
        }

        // each rule's own text, to show it and copy it
        return InsightRuleText.Split(yaml) is { } texts && texts.Count == rules.Count
            ? rules.Select((rule, i) => rule with { Yaml = texts[i] }).ToList()
            : rules;
    }

    private static InsightRule ParseRule(JsonObject node, string source)
    {
        var id = Required(node, "id");
        if (node["disabled"]?.ToString() is "true" or "True")
        {
            return new InsightRule { Id = id, Title = id, Message = "", Disabled = true, Source = source };
        }

        var analyzer = String(node, "analyzer");
        var when = node["when"] is { } w ? ParseCondition(w, "when") : null;
        if (when is null && analyzer is null)
        {
            throw new FormatException("when: is required (the condition to look for)");
        }

        if (analyzer is not null && !InsightAnalyzers.Names.Contains(analyzer))
        {
            throw new FormatException($"analyzer: '{analyzer}' isn't one of {string.Join(", ", InsightAnalyzers.Names)}");
        }

        var target = Enum(node, "target", InsightTarget.Object);
        var kinds = Strings(node, "kinds");
        if (kinds.Count == 0 && target == InsightTarget.Object && analyzer is null)
        {
            throw new FormatException("kinds: is required (e.g. [ Deployment ]), unless target: podSpec");
        }

        return new InsightRule
        {
            Id = id,
            Title = Required(node, "title"),
            Category = Enum(node, "category", InsightCategory.Health),
            Severity = Enum(node, "severity", InsightSeverity.Warning),
            Kinds = kinds,
            Target = target,
            Each = Strings(node, "each"),
            When = when,
            Show = Strings(node, "show"),
            Message = Required(node, "message"),
            Why = String(node, "why") ?? string.Empty,
            Fix = String(node, "fix") ?? string.Empty,
            Autofix = node["autofix"] is JsonObject autofix ? ParseAutofix(autofix) : null,
            Analyzer = analyzer,
            Source = source
        };
    }

    private static InsightAutofix ParseAutofix(JsonObject node)
    {
        var patch = String(node, "patch");
        var create = String(node, "create");
        if ((patch is null) == (create is null))
        {
            throw new FormatException("autofix: give either patch: (merged into the object) or create: (a new object)");
        }

        var ask = node["ask"] is JsonArray list
            ? list.Select((a, i) => a is JsonObject o
                ? new FixInput(Required(o, "name"), String(o, "label") ?? Required(o, "name"), String(o, "default"))
                : throw new FormatException($"autofix.ask[{i}] must be a mapping (name:, label:, default:)")).ToList()
            : [];

        // every {{value}} must be asked for, or the YAML would be sent with the braces in it
        var asked = ask.Select(a => a.Name).ToHashSet();
        var missing = Editing.TemplatePlaceholders.Find(patch ?? create!).Select(p => p.Name).FirstOrDefault(n => !asked.Contains(n));
        if (missing is not null)
        {
            throw new FormatException($"autofix: {{{{{missing}}}}} isn't in ask:");
        }

        var on = String(node, "on");
        if (on is not (null or "object" or "controller"))
        {
            throw new FormatException("autofix.on: must be object (the default) or controller");
        }

        if (on == "controller" && patch is null)
        {
            throw new FormatException("autofix.on: controller needs a patch:");
        }

        return new InsightAutofix
        {
            Patch = patch, Create = create, Ask = ask, Warning = String(node, "warning"), Title = String(node, "title"), OnController = on == "controller"
        };
    }

    // a list is "all of"; a mapping is all/any/not, or a path with one test
    private static InsightCondition ParseCondition(JsonNode node, string where)
    {
        if (node is JsonArray array)
        {
            return new AllCondition(array.Select((c, i) => ParseCondition(c ?? throw new FormatException($"{where}[{i}] is empty"), $"{where}[{i}]")).ToList());
        }

        if (node is not JsonObject map)
        {
            throw new FormatException($"{where}: a condition is a mapping (path: and a test) or a list of them");
        }

        if (map["all"] is { } all)
        {
            return ParseCondition(all is JsonArray ? all : new JsonArray(all.DeepClone()), $"{where}.all");
        }

        if (map["any"] is JsonArray any)
        {
            return new AnyCondition(any.Select((c, i) => ParseCondition(c!, $"{where}.any[{i}]")).ToList());
        }

        if (map["not"] is { } not)
        {
            return new NotCondition(ParseCondition(not, $"{where}.not"));
        }

        var path = String(map, "path") ?? throw new FormatException($"{where}: needs path: (or all:, any:, not:)");
        var tests = map.Where(p => p.Key != "path").ToList();
        if (tests.Count != 1 || !Ops.TryGetValue(tests[0].Key, out var op))
        {
            throw new FormatException($"{where} ({path}): give one test: {string.Join(", ", Ops.Keys)}");
        }

        var values = tests[0].Value switch
        {
            JsonArray list => list.Select(v => v?.ToString() ?? "").ToList(),
            null => [""],
            var single => [single.ToString()]
        };

        if (op is TestOp.Matches or TestOp.NotMatches)
        {
            try
            {
                _ = new System.Text.RegularExpressions.Regex(values[0]);
            }
            catch (ArgumentException e)
            {
                throw new FormatException($"{where} ({path}): not a valid regular expression: {e.Message}");
            }
        }

        if (op == TestOp.OlderThan && InsightEngine.ParseDuration(values[0]) is null)
        {
            throw new FormatException($"{where} ({path}): olderThan takes a duration such as 30s, 5m, 2h or 1d");
        }

        return new TestCondition(path, op, values);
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
