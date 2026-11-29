using System.Text.Json;
using System.Text.Json.Nodes;
using KubeKeel.Api;
using KubeKeel.Editing;
using KubeKeel.Resources;

namespace KubeKeel.Insights;

/// <summary>
/// One-click fixes: a rule's <see cref="InsightAutofix"/> turned into a patch for a finding's object (or, for a new
/// object, YAML to review in Apply YAML), previewed, dry-run on the server, then applied.
/// </summary>
public static class InsightFixes
{
    /// <summary>Whether the finding can be fixed in place (a patch), or with a new object (create).</summary>
    public static bool CanFix(InsightFinding finding) => finding.Rule.Autofix switch
    {
        null => false,
        { Create: not null } => true,
        // on the pod's controller: only when it was found (a scan lists them; the drawer, looking at a pod alone, can't)
        { OnController: true } => finding.Controller is not null,
        // a Pod's spec can't be changed once it's running (and its controller would replace it anyway)
        _ => !(finding.Rule.Target == InsightTarget.PodSpec && finding.Object.Kind == "Pod")
    };

    /// <summary>The object a patch goes to: the finding's, or (<c>on: controller</c>) the Deployment, StatefulSet... running its pod.</summary>
    public static KubeObject PatchedObject(InsightFinding finding) =>
        finding.Rule.Autofix is { OnController: true } && finding.Controller is { } controller ? controller : finding.Object;

    // patches written against the pod spec: a podSpec rule's, or one applied to a pod's controller
    private static bool IntoPodSpec(InsightFinding finding) =>
        finding.Rule.Target == InsightTarget.PodSpec || finding.Rule.Autofix is { OnController: true };

    public static bool IsPatch(InsightFinding finding) => finding.Rule.Autofix?.Patch is not null;

    /// <summary>The values to ask for, with defaults filled in from this finding.</summary>
    public static IReadOnlyList<TemplateParameter> Inputs(InsightFinding finding) =>
        (finding.Rule.Autofix?.Ask ?? []).Select(a => new TemplateParameter(a.Name,
            finding.Suggestions.GetValueOrDefault(a.Name) ?? (a.Default is null ? null : InsightEngine.Expand(finding, a.Default)), a.Label)).ToList();

    /// <summary>The patch as JSON, wrapped to reach the pod template for a podSpec rule.</summary>
    /// <exception cref="FormatException">The rule's patch isn't valid YAML once filled in.</exception>
    public static string PatchJson(InsightFinding finding, IReadOnlyDictionary<string, string> values)
    {
        var fix = finding.Rule.Autofix?.Patch ?? throw new InvalidOperationException($"{finding.Rule.Id} has no patch");
        var node = ParseYaml(Fill(finding, fix, values));
        if (IntoPodSpec(finding))
        {
            // from the inside out: spec, template, spec (and jobTemplate, spec for a CronJob)
            var path = PatchedObject(finding).Kind == "CronJob" ? new[] { "spec", "jobTemplate", "spec", "template", "spec" } : ["spec", "template", "spec"];
            foreach (var key in path.Reverse())
            {
                node = new JsonObject { [key] = node };
            }
        }

        return node.ToJsonString();
    }

    /// <summary>The patch, as YAML, for the preview.</summary>
    public static string PatchPreview(InsightFinding finding, IReadOnlyDictionary<string, string> values)
    {
        using var doc = JsonDocument.Parse(PatchJson(finding, values));
        return KubeObject.YamlOf(doc.RootElement);
    }

    /// <summary>The new object's YAML (a create fix), for Apply YAML.</summary>
    public static string CreateYaml(InsightFinding finding, IReadOnlyDictionary<string, string> values)
    {
        var yaml = Fill(finding, finding.Rule.Autofix?.Create ?? throw new InvalidOperationException($"{finding.Rule.Id} doesn't create anything"), values);

        // written out again so a value filled in as JSON ({path} of a map, such as a selector) reads as YAML; the
        // comments at the top (what it does, what to check) are kept
        var comments = yaml.ReplaceLineEndings("\n").Split('\n').TakeWhile(l => l.TrimStart().StartsWith('#') || l.Trim().Length == 0)
            .Where(l => l.Trim().Length > 0);
        var documents = YamlJson.ParseDocuments(yaml).Where(d => d is not null).Select(d =>
        {
            using var doc = JsonDocument.Parse(d!.ToJsonString());
            return KubeObject.YamlOf(doc.RootElement).ReplaceLineEndings("\n").TrimEnd('\n');
        });

        return string.Join("\n", comments.Append(string.Join("\n---\n", documents))) + "\n";
    }

    /// <summary>
    /// Strategic merge for built-in kinds (containers merge by name: a patch naming one container leaves the others);
    /// a JSON merge patch for custom resources, which don't support it.
    /// </summary>
    public static string PatchType(ResourceType type) =>
        type.IsCore || !type.Group.Contains('.') || type.Group.EndsWith(".k8s.io", StringComparison.Ordinal)
            ? PatchTypes.StrategicMerge
            : PatchTypes.MergePatch;

    /// <summary>Patches the object; with <paramref name="dryRun"/> the server validates it (admission included) and saves nothing.</summary>
    /// <exception cref="KubeApiException">The server refused it (not allowed, invalid, a webhook said no).</exception>
    public static Task<JsonElement> ApplyAsync(IKubeApi api, ResourceType type, InsightFinding finding, IReadOnlyDictionary<string, string> values,
        bool dryRun, CancellationToken cancellationToken = default) =>
        api.PatchAsync(PathOf(type, finding) + (dryRun ? "?dryRun=All" : ""), PatchType(type), PatchJson(finding, values), cancellationToken);

    /// <summary>
    /// Applies the fix, having first read the object, and returns how to undo it: a patch putting back the values it
    /// changed (and removing what it added), as they were just before.
    /// </summary>
    /// <exception cref="KubeApiException">The server refused it.</exception>
    public static async Task<InsightUndo> ApplyWithUndoAsync(IKubeApi api, ResourceType type, InsightFinding finding,
        IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken = default)
    {
        var path = PathOf(type, finding);
        var before = await api.GetAsync(path, cancellationToken);
        var patch = PatchJson(finding, values);
        var contentType = PatchType(type);
        var undo = Reverse(before, JsonNode.Parse(patch), contentType == PatchTypes.StrategicMerge)!.ToJsonString();

        await api.PatchAsync(path, contentType, patch, cancellationToken);
        var target = PatchedObject(finding);
        return new InsightUndo(path, contentType, undo, $"{target.Kind} {(target.Namespace is null ? "" : target.Namespace + "/")}{target.Name}");
    }

    /// <summary>Puts back what a fix changed.</summary>
    public static Task<JsonElement> UndoAsync(IKubeApi api, InsightUndo undo, CancellationToken cancellationToken = default) =>
        api.PatchAsync(undo.Path, undo.ContentType, undo.Patch, cancellationToken);

    /// <summary>
    /// The patch that reverses <paramref name="patch"/> on <paramref name="before"/>: each value it sets goes back to
    /// what it was, or is removed (null) if it wasn't there. In a strategic merge, a list of named items (containers)
    /// is matched by name; a container the patch added is deleted. Otherwise a list is put back whole.
    /// </summary>
    public static JsonNode? Reverse(JsonElement? before, JsonNode? patch, bool strategic)
    {
        if (patch is not JsonObject changes)
        {
            return Copy(before);
        }

        if (before is not { ValueKind: JsonValueKind.Object } was)
        {
            return null; // the whole object is new: remove it
        }

        var result = new JsonObject();
        foreach (var (key, value) in changes)
        {
            JsonElement? previous = was.TryGetProperty(key, out var p) ? p : null;
            if (value is JsonObject)
            {
                result[key] = Reverse(previous, value, strategic);
            }
            else if (strategic && value is JsonArray items && items.All(i => i is JsonObject o && o["name"] is not null))
            {
                var reversed = new JsonArray();
                foreach (var item in items.Cast<JsonObject>())
                {
                    var name = item["name"]!.ToString();
                    var match = previous is { ValueKind: JsonValueKind.Array } list
                        ? list.EnumerateArray().Where(e => e.TryGetProperty("name", out var n) && n.GetString() == name).Select(e => (JsonElement?)e).FirstOrDefault()
                        : null;
                    var back = match is null ? new JsonObject { ["$patch"] = "delete" } : (JsonObject)Reverse(match, item, strategic)!;
                    back["name"] = name;
                    reversed.Add(back);
                }

                result[key] = reversed;
            }
            else
            {
                result[key] = Copy(previous);
            }
        }

        return result;
    }

    private static JsonNode? Copy(JsonElement? value) =>
        value is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } v ? JsonNode.Parse(v.GetRawText()) : null;

    private static string PathOf(ResourceType type, InsightFinding finding)
    {
        var target = PatchedObject(finding);
        return type.ObjectPath(target.Namespace, target.Name);
    }

    // {{asked}} first (so a value can't be mistaken for a path), then {path} from the finding
    private static string Fill(InsightFinding finding, string yaml, IReadOnlyDictionary<string, string> values) =>
        InsightEngine.Expand(finding, TemplatePlaceholders.Fill(yaml, values));

    private static JsonNode ParseYaml(string yaml)
    {
        try
        {
            return YamlJson.ParseSingle(yaml) ?? throw new FormatException("the patch is empty");
        }
        catch (YamlParseException e)
        {
            throw new FormatException($"the fix isn't valid YAML once filled in: {e.Message}", e);
        }
    }
}

/// <summary>How to put back what a fix changed.</summary>
/// <param name="Path">The object's API path.</param>
/// <param name="What">For people: "Deployment shop/web".</param>
public sealed record InsightUndo(string Path, string ContentType, string Patch, string What);
