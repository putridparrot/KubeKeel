using System.Globalization;
using System.Text.Json;
using k8s;
using KubePilot.Extensions;
using YamlDotNet.Serialization;

namespace KubePilot.Resources;

/// <summary>
/// Any Kubernetes object, kept as its raw JSON so that built-in kinds and CRDs are handled the same way.
/// Common metadata is surfaced as properties; typed models are available on demand via <see cref="As{T}"/>.
/// </summary>
public sealed class KubeObject
{
    private object? _typed;

    public KubeObject(JsonElement json, string? kind = null, string? apiVersion = null)
    {
        Json = json;

        var metadata = json.TryGetProperty("metadata", out var m) ? m : default;
        Name = GetString(metadata, "name") ?? string.Empty;
        Namespace = GetString(metadata, "namespace");
        Uid = GetString(metadata, "uid");
        ResourceVersion = GetString(metadata, "resourceVersion");
        CreationTimestamp = ParseTime(GetString(metadata, "creationTimestamp"));
        DeletionTimestamp = ParseTime(GetString(metadata, "deletionTimestamp"));

        // list items don't carry kind/apiVersion, so the caller supplies them from the resource type
        Kind = GetString(json, "kind") ?? kind;
        ApiVersion = GetString(json, "apiVersion") ?? apiVersion;
    }

    public JsonElement Json { get; }
    public string Name { get; }
    public string? Namespace { get; }
    public string? Uid { get; }
    public string? ResourceVersion { get; }
    public string? Kind { get; }
    public string? ApiVersion { get; }
    public DateTimeOffset? CreationTimestamp { get; }
    public DateTimeOffset? DeletionTimestamp { get; }

    /// <summary>Identity within a resource type: "namespace/name", or "name" for cluster-scoped objects.</summary>
    public string Key => KeyFor(Namespace, Name);

    public static string KeyFor(string? ns, string name) => string.IsNullOrEmpty(ns) ? name : $"{ns}/{name}";

    public string Age => CreationTimestamp?.UtcDateTime is { } created ? ((DateTime?)created).ToAge() : string.Empty;

    /// <summary>Walks a property path, e.g. <c>Get("status", "phase")</c>. Returns null if any step is missing.</summary>
    public JsonElement? Get(params string[] path)
    {
        var current = Json;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
            {
                return null;
            }
        }

        return current;
    }

    /// <summary>The value at a path as display text (strings unquoted, numbers/bools as-is).</summary>
    public string? GetString(params string[] path) => Get(path) is { } value ? AsText(value) : null;

    public long? GetInt64(params string[] path) =>
        Get(path) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var n) ? n : null;

    /// <summary>A timestamp at a path (RFC 3339 string), or null if missing or unparseable.</summary>
    public DateTimeOffset? GetTime(params string[] path) => ParseTime(GetString(path));

    public IEnumerable<JsonElement> GetArray(params string[] path) =>
        Get(path) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : [];

    public IReadOnlyDictionary<string, string> Labels => GetStringMap("metadata", "labels");
    public IReadOnlyDictionary<string, string> Annotations => GetStringMap("metadata", "annotations");

    /// <summary>Deserialises to a typed model (e.g. <c>V1Pod</c>), cached after the first call.</summary>
    public T As<T>() where T : class =>
        _typed as T ?? (T)(_typed = KubernetesJson.Deserialize<T>(Json.GetRawText()));

    /// <summary>
    /// The object as YAML, with kind/apiVersion first like kubectl's output. metadata.managedFields is
    /// left out unless asked for (kubectl hides it too; it's long and rarely what you're looking for).
    /// </summary>
    public string ToYaml(bool includeManagedFields = false)
    {
        var graph = (Dictionary<string, object?>)ToPlain(Json)!;
        if (!includeManagedFields && graph.GetValueOrDefault("metadata") is Dictionary<string, object?> metadata)
        {
            metadata.Remove("managedFields");
        }

        var ordered = new Dictionary<string, object?>();
        if (ApiVersion is not null) ordered["apiVersion"] = ApiVersion;
        if (Kind is not null) ordered["kind"] = Kind;
        foreach (var (key, value) in graph)
        {
            ordered.TryAdd(key, value);
        }

        // quote strings that would otherwise read back as another type ("true", "8080", "null", "1e3"...),
        // so editing and saving YAML round-trips string values exactly
        return new SerializerBuilder().WithQuotingNecessaryStrings().Build().Serialize(ordered);
    }

    /// <summary>Any JSON value as YAML (same quoting rules as <see cref="ToYaml(bool)"/>), e.g. Helm values.</summary>
    public static string YamlOf(JsonElement element) =>
        element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? string.Empty
            : new SerializerBuilder().WithQuotingNecessaryStrings().Build().Serialize(ToPlain(element));

    private IReadOnlyDictionary<string, string> GetStringMap(params string[] path)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Get(path) is { ValueKind: JsonValueKind.Object } map)
        {
            foreach (var property in map.EnumerateObject())
            {
                result[property.Name] = AsText(property.Value) ?? string.Empty;
            }
        }

        return result;
    }

    private static string? GetString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) ? AsText(value) : null;

    private static string? AsText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => value.GetRawText()
    };

    private static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    private static object? ToPlain(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => ToPlain(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Select(ToPlain).ToList(),
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };
}
