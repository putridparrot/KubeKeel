using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using KubeKeel.Metrics;
using KubeKeel.Resources;

namespace KubeKeel.Insights;

/// <summary>A value a finding is based on, so the user can see how it came about.</summary>
public sealed record InsightEvidence(string Label, string Value);

/// <param name="Part">The item it's about within the object (a container's name), when the rule looks at each of a list.</param>
public sealed record InsightFinding(InsightRule Rule, KubeObject Object, string? Part, string Message, IReadOnlyList<InsightEvidence> Evidence)
{
    /// <summary>Usually the rule's; an analyzer can raise it (a quota that's full, not just nearly).</summary>
    public InsightSeverity Severity { get; init; } = Rule.Severity;

    public string Key => $"{Rule.Id}|{Object.Kind}|{Object.Key}|{Part}";

    /// <summary>What the rule's paths started from (the pod spec, for a podSpec rule); the object when not set.</summary>
    public JsonElement? Target { get; init; }

    /// <summary>The item of <c>each</c> it's about.</summary>
    public JsonElement? Item { get; init; }

    /// <summary>For a pod's finding: the Deployment, StatefulSet, DaemonSet or CronJob that runs it (when it was listed).</summary>
    public KubeObject? Controller { get; init; }

    /// <summary>Values an analyzer works out for the fix (a memory limit from what was used), over the rule's defaults.</summary>
    public IReadOnlyDictionary<string, string> Suggestions { get; init; } = new Dictionary<string, string>();
}

/// <summary>What the rules look at.</summary>
public sealed record InsightInput(IReadOnlyList<KubeObject> Objects, DateTimeOffset Now)
{
    /// <summary>PodMetrics by pod key (namespace/name), when the cluster has metrics-server.</summary>
    public IReadOnlyDictionary<string, KubeObject> PodMetrics { get; init; } = new Dictionary<string, KubeObject>();

    /// <summary>
    /// The last vulnerability scan of an image (by the reference scanned: a digest or an image as written), when one's
    /// been run (scans are on request, with Trivy); null for none.
    /// </summary>
    public Func<string, KubeKeel.Security.ImageScan?> ImageScans { get; init; } = _ => null;

    /// <summary>CPU and memory use over the last days, from Prometheus, when the scan could read it; null for none.</summary>
    public UsageHistory? Usage { get; init; }

    /// <summary>When the efficiency rules speak up, and what they suggest (Settings → Insights).</summary>
    public EfficiencyThresholds Efficiency { get; init; } = new();

    /// <summary>
    /// True for a scan (every object of the kinds the rules need, so "there's no PodDisruptionBudget" means none).
    /// False for one object on its own (the details drawer): rules that look across objects are skipped, and an
    /// object run by a controller is judged on its own rather than left to the controller.
    /// </summary>
    public bool Complete { get; init; } = true;

    private ILookup<string?, KubeObject>? _byKind;

    public IEnumerable<KubeObject> OfKind(string kind) => (_byKind ??= Objects.ToLookup(o => o.Kind))[kind];
}

/// <summary>Runs rules over objects.</summary>
public static partial class InsightEngine
{
    // run by these, so reported on them (a Deployment's pods are the Deployment's problem)
    private static readonly HashSet<string> Controllers = ["ReplicaSet", "Deployment", "StatefulSet", "DaemonSet", "Job", "CronJob"];

    public static IReadOnlyList<InsightFinding> Evaluate(IEnumerable<InsightRule> rules, InsightInput input)
    {
        var findings = new List<InsightFinding>();
        foreach (var rule in rules)
        {
            if (rule.Analyzer is { } name)
            {
                var analyzer = InsightAnalyzers.Get(name);
                if (input.Complete || !analyzer.NeedsEverything)
                {
                    findings.AddRange(WithControllers(rule, analyzer.Run(rule, input), input));
                }

                continue;
            }

            foreach (var kind in rule.AppliesTo)
            {
                foreach (var item in input.OfKind(kind))
                {
                    findings.AddRange(WithControllers(rule, Check(rule, item, input), input));
                }
            }
        }

        return findings;
    }

    // a fix that goes to the pod's controller needs to know it
    private static IEnumerable<InsightFinding> WithControllers(InsightRule rule, IEnumerable<InsightFinding> findings, InsightInput input) =>
        rule.Autofix is { OnController: true } ? findings.Select(f => f with { Controller = TopController(f.Object, input) }) : findings;

    /// <summary>
    /// What runs the object, at the top: a pod's ReplicaSet's Deployment, a Job's CronJob. Null when it has no
    /// controller, or the controller wasn't listed.
    /// </summary>
    public static KubeObject? TopController(KubeObject item, InsightInput input)
    {
        KubeObject? top = null;
        var current = item;
        for (var depth = 0; depth < 5; depth++)
        {
            var owner = current.GetArray("metadata", "ownerReferences")
                .FirstOrDefault(r => r.TryGetProperty("controller", out var c) && c.ValueKind == JsonValueKind.True);
            if (owner.ValueKind != JsonValueKind.Object || owner.GetProperty("kind").GetString() is not { } kind || owner.GetProperty("name").GetString() is not { } name)
            {
                break;
            }

            var next = input.OfKind(kind).FirstOrDefault(o => o.Name == name && o.Namespace == current.Namespace);
            if (next is null)
            {
                break;
            }

            top = current = next;
        }

        // stopped short (a ReplicaSet whose Deployment wasn't listed): patching it would be undone by its owner
        return top is not null && ControllerOf(top) is null ? top : null;
    }

    /// <summary>One rule against one object.</summary>
    public static IEnumerable<InsightFinding> Check(InsightRule rule, KubeObject item, InsightInput input)
    {
        if (rule.When is null)
        {
            yield break;
        }

        JsonElement root;
        if (rule.Target == InsightTarget.PodSpec)
        {
            if (input.Complete && ControllerOf(item) is { } owner && Controllers.Contains(owner))
            {
                yield break; // reported on its controller
            }

            if (PodSpecOf(item) is not { } spec)
            {
                yield break;
            }

            root = spec;
        }
        else
        {
            root = item.Json;
        }

        var scope = new Scope(root, item.Json, input.Now);
        IEnumerable<JsonElement?> items = rule.Each.Count == 0
            ? [null]
            : rule.Each.SelectMany(path => Values(scope, root, path)).Select(e => (JsonElement?)e);

        foreach (var current in items)
        {
            var at = current ?? root;
            var evidence = new List<InsightEvidence>();
            if (!Holds(rule.When, scope, at, evidence))
            {
                continue;
            }

            foreach (var path in rule.Show)
            {
                Record(evidence, path, Values(scope, at, path));
            }

            var part = current is { ValueKind: JsonValueKind.Object } c && c.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            yield return new InsightFinding(rule, item, part, Fill(rule.Message, scope, at), evidence) { Target = root, Item = current };
        }
    }

    /// <summary>The pod spec a Pod has, or a workload's pod template has.</summary>
    public static JsonElement? PodSpecOf(KubeObject item) => item.Kind switch
    {
        "Pod" => item.Get("spec"),
        "CronJob" => item.Get("spec", "jobTemplate", "spec", "template", "spec"),
        _ => item.Get("spec", "template", "spec")
    };

    /// <summary>The kind of the object's controlling owner, if it has one.</summary>
    public static string? ControllerOf(KubeObject item) =>
        item.GetArray("metadata", "ownerReferences")
            .Where(r => r.TryGetProperty("controller", out var c) && c.ValueKind == JsonValueKind.True)
            .Select(r => r.TryGetProperty("kind", out var k) ? k.GetString() : null)
            .FirstOrDefault();

    // ---------- conditions ----------

    private sealed record Scope(JsonElement Target, JsonElement Object, DateTimeOffset Now);

    private static bool Holds(InsightCondition condition, Scope scope, JsonElement at, List<InsightEvidence> evidence) => condition switch
    {
        AllCondition all => all.Conditions.All(c => Holds(c, scope, at, evidence)),
        AnyCondition any => any.Conditions.Any(c => Holds(c, scope, at, evidence)),
        NotCondition not => !Holds(not.Condition, scope, at, evidence),
        TestCondition test => Test(test, scope, at, evidence),
        _ => false
    };

    private static bool Test(TestCondition test, Scope scope, JsonElement at, List<InsightEvidence> evidence)
    {
        var values = Values(scope, at, test.Path);
        Record(evidence, test.Path, values);

        var texts = values.Select(Text).ToList();
        var first = test.Values[0];
        return test.Op switch
        {
            TestOp.Exists => texts.Any(t => t.Length > 0) == !first.Equals("false", StringComparison.OrdinalIgnoreCase),
            TestOp.Equals => texts.Any(t => Same(t, first)),
            TestOp.NotEquals => !texts.Any(t => Same(t, first)),
            TestOp.In => texts.Any(t => test.Values.Any(v => Same(t, v))),
            TestOp.NotIn => !texts.Any(t => test.Values.Any(v => Same(t, v))),
            TestOp.Matches => texts.Any(t => Regex.IsMatch(t, first)),
            TestOp.NotMatches => !texts.Any(t => Regex.IsMatch(t, first)),
            TestOp.Above => Compare(texts, first, c => c > 0),
            TestOp.Below => Compare(texts, first, c => c < 0),
            TestOp.AtLeast => Compare(texts, first, c => c >= 0),
            TestOp.AtMost => Compare(texts, first, c => c <= 0),
            TestOp.ContainsAny => values.SelectMany(v => v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().ToList() : new List<JsonElement> { v })
                .Select(Text).Any(t => test.Values.Any(v => Same(t, v))),
            TestOp.OlderThan => ParseDuration(first) is { } age && texts.Any(t =>
                DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) && scope.Now - time > age),
            _ => false
        };
    }

    // booleans regardless of case (YAML's True), everything else exactly
    private static bool Same(string actual, string expected) =>
        actual == expected || (actual is "true" or "false" && actual.Equals(expected, StringComparison.OrdinalIgnoreCase));

    private static bool Compare(IEnumerable<string> texts, string limit, Func<int, bool> test) =>
        Number(limit) is { } l && texts.Any(t => Number(t) is { } n && test(n.CompareTo(l)));

    // plain numbers, and quantities (250m, 128Mi)
    private static decimal? Number(string text) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : ResourceMetrics.Parse(text);

    /// <summary>"30s", "5m", "2h", "1d".</summary>
    public static TimeSpan? ParseDuration(string text)
    {
        var match = DurationPattern().Match(text.Trim());
        if (!match.Success)
        {
            return null;
        }

        var n = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        return match.Groups[2].Value switch
        {
            "s" => TimeSpan.FromSeconds(n),
            "m" => TimeSpan.FromMinutes(n),
            "h" => TimeSpan.FromHours(n),
            _ => TimeSpan.FromDays(n)
        };
    }

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)([smhd])$")]
    private static partial Regex DurationPattern();

    // ---------- paths, values and messages ----------

    private static IReadOnlyList<JsonElement> Values(Scope scope, JsonElement at, string path)
    {
        var (from, rest) = path.StartsWith("$object.", StringComparison.Ordinal) ? (scope.Object, path[7..])
            : path.StartsWith("$.", StringComparison.Ordinal) ? (scope.Target, path[1..])
            : (at, "." + path);

        try
        {
            return JsonPathLite.Evaluate(from, rest);
        }
        catch (FormatException)
        {
            return [];
        }
    }

    private static void Record(List<InsightEvidence> evidence, string path, IReadOnlyList<JsonElement> values)
    {
        if (evidence.Any(e => e.Label == path))
        {
            return;
        }

        var text = string.Join(", ", values.Select(Display).Where(t => t.Length > 0));
        evidence.Add(new InsightEvidence(path, text.Length == 0 ? "(not set)" : text));
    }

    private static string Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => value.GetRawText()
    };

    // for people: a list of values as "a, b" rather than its JSON
    private static string Display(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(v => v.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            ? string.Join(", ", value.EnumerateArray().Select(Text))
            : Text(value);

    /// <summary>
    /// Fills <c>{path}</c> placeholders in text (a fix's YAML, a default value) from a finding, as its message was:
    /// from the item, <c>{$.path}</c> the target, <c>{$object.path}</c> the object. <c>{path|fallback}</c> gives a
    /// value for when the path has none.
    /// </summary>
    public static string Expand(InsightFinding finding, string text)
    {
        var target = finding.Target ?? finding.Object.Json;
        return Fill(text, new Scope(target, finding.Object.Json, DateTimeOffset.UtcNow), finding.Item ?? target);
    }

    // {path} from the item, {$.path} from the target, {$object.path} from the object; {path|fallback}
    private static string Fill(string message, Scope scope, JsonElement at) =>
        PlaceholderPattern().Replace(message, m =>
        {
            var text = string.Join(", ", Values(scope, at, m.Groups[1].Value.Trim()).Select(Display).Where(t => t.Length > 0));
            return text.Length > 0 ? text : m.Groups[2].Success ? m.Groups[2].Value : "?";
        });

    // {{asked}} values (a fix's) aren't paths: a name never directly follows a second '{'
    [GeneratedRegex(@"(?<!\{)\{([$A-Za-z_][^{}|]*)(?:\|([^{}]*))?\}(?!\})")]
    private static partial Regex PlaceholderPattern();
}
