using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KubePilot.Editing;

/// <summary>One RFC 6902 operation.</summary>
public sealed record JsonPatchOperation(string Op, string Path, JsonNode? Value = null)
{
    public const string Add = "add";
    public const string Remove = "remove";
    public const string Replace = "replace";
    public const string Test = "test";

    public override string ToString() => Op == Remove ? $"{Op} {Path}" : $"{Op} {Path} = {Value?.ToJsonString() ?? "null"}";
}

/// <summary>
/// Builds a minimal RFC 6902 JSON Patch that turns one document into another: objects are compared key by
/// key, equal-length arrays element by element, and anything else that differs is replaced.
/// </summary>
public static class JsonPatch
{
    public static List<JsonPatchOperation> Diff(JsonNode? from, JsonNode? to)
    {
        var operations = new List<JsonPatchOperation>();
        Diff(from, to, string.Empty, operations);
        return operations;
    }

    private static void Diff(JsonNode? from, JsonNode? to, string path, List<JsonPatchOperation> operations)
    {
        if (from is JsonObject fromObject && to is JsonObject toObject)
        {
            foreach (var (key, value) in fromObject)
            {
                var childPath = $"{path}/{Escape(key)}";
                if (!toObject.TryGetPropertyValue(key, out var target))
                {
                    operations.Add(new JsonPatchOperation(JsonPatchOperation.Remove, childPath));
                }
                else
                {
                    Diff(value, target, childPath, operations);
                }
            }

            foreach (var (key, value) in toObject)
            {
                if (!fromObject.ContainsKey(key))
                {
                    operations.Add(new JsonPatchOperation(JsonPatchOperation.Add, $"{path}/{Escape(key)}", value?.DeepClone()));
                }
            }

            return;
        }

        if (from is JsonArray fromArray && to is JsonArray toArray && fromArray.Count == toArray.Count)
        {
            for (var i = 0; i < fromArray.Count; i++)
            {
                Diff(fromArray[i], toArray[i], $"{path}/{i}", operations);
            }

            return;
        }

        if (!AreEqual(from, to))
        {
            operations.Add(new JsonPatchOperation(JsonPatchOperation.Replace, path, to?.DeepClone()));
        }
    }

    /// <summary>Deep equality where numbers compare by value (so 1 equals 1.0).</summary>
    public static bool AreEqual(JsonNode? a, JsonNode? b)
    {
        switch (a, b)
        {
            case (null, null):
                return true;
            case (null, _) or (_, null):
                return false;
            case (JsonObject x, JsonObject y):
                return x.Count == y.Count && x.All(p => y.TryGetPropertyValue(p.Key, out var other) && AreEqual(p.Value, other));
            case (JsonArray x, JsonArray y):
                return x.Count == y.Count && x.Zip(y).All(pair => AreEqual(pair.First, pair.Second));
            case (JsonValue x, JsonValue y):
            {
                var kindA = x.GetValueKind();
                var kindB = y.GetValueKind();
                if (kindA != kindB)
                {
                    return false;
                }

                return kindA switch
                {
                    JsonValueKind.Number => decimal.TryParse(x.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var m) &&
                                            decimal.TryParse(y.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
                        ? m == n
                        : x.ToJsonString() == y.ToJsonString(),
                    JsonValueKind.String => x.GetValue<string>() == y.GetValue<string>(),
                    _ => x.ToJsonString() == y.ToJsonString()
                };
            }
            default:
                return false;
        }
    }

    public static string Serialize(IEnumerable<JsonPatchOperation> operations)
    {
        var array = new JsonArray();
        foreach (var operation in operations)
        {
            var item = new JsonObject { ["op"] = operation.Op, ["path"] = operation.Path };
            if (operation.Op != JsonPatchOperation.Remove)
            {
                item["value"] = operation.Value?.DeepClone();
            }

            array.Add(item);
        }

        return array.ToJsonString();
    }

    /// <summary>JSON Pointer escaping: "~" becomes "~0" and "/" becomes "~1" (e.g. label keys like "app.kubernetes.io/name").</summary>
    public static string Escape(string key) => key.Replace("~", "~0").Replace("/", "~1");
}
