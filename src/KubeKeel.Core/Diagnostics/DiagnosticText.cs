using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KubeKeel.Diagnostics;

/// <summary>Tidies an action's text output for reading: metrics as a table, logs as lines, JSON indented.</summary>
public static class DiagnosticText
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string Format(string text, RecipeFormat format)
    {
        try
        {
            return format switch
            {
                RecipeFormat.Json => FormatJson(text),
                RecipeFormat.Metrics => FormatMetrics(text),
                RecipeFormat.Logs => FormatLogs(text),
                _ => text
            };
        }
        catch (JsonException)
        {
            return text; // not what was expected: show it as it is
        }
    }

    // an object's keys sorted (environment variables), anything else indented
    private static string FormatJson(string text)
    {
        var node = JsonNode.Parse(text);
        if (node is JsonObject obj && obj.All(p => p.Value is JsonValue))
        {
            var width = obj.Select(p => p.Key.Length).DefaultIfEmpty(0).Max();
            return string.Join("\n", obj.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key.PadRight(width)}  {p.Value}"));
        }

        return node?.ToJsonString(Indented) ?? string.Empty;
    }

    // dotnet-monitor's livemetrics: one JSON object per sample; show each counter's latest value, by provider
    private static string FormatMetrics(string text)
    {
        var latest = new Dictionary<(string Provider, string Name), (string Value, string Unit)>();
        var order = new List<(string, string)>();
        foreach (var line in Lines(text))
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            var provider = Get(root, "provider") ?? "";
            var name = Get(root, "displayName") ?? Get(root, "name") ?? "?";
            var tags = Get(root, "tags");
            if (!string.IsNullOrEmpty(tags))
            {
                name += $" ({tags})";
            }

            var value = root.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number
                ? v.GetDouble().ToString(v.GetDouble() % 1 == 0 ? "N0" : "N2", CultureInfo.InvariantCulture)
                : v.ToString();
            var key = (provider, name);
            if (!latest.ContainsKey(key))
            {
                order.Add(key);
            }

            latest[key] = (value, Get(root, "unit") ?? "");
        }

        if (latest.Count == 0)
        {
            return "(no samples)";
        }

        var width = order.Max(k => k.Item2.Length);
        var builder = new StringBuilder();
        foreach (var group in order.GroupBy(k => k.Item1))
        {
            builder.Append(group.Key).Append('\n');
            foreach (var key in group)
            {
                var (value, unit) = latest[key];
                builder.Append($"  {key.Item2.PadRight(width)}  {value} {unit}".TrimEnd()).Append('\n');
            }

            builder.Append('\n');
        }

        return builder.ToString().TrimEnd();
    }

    // dotnet-monitor's logs (ndjson): "12:00:01.234 Information Category: message"
    private static string FormatLogs(string text)
    {
        var builder = new StringBuilder();
        foreach (var line in Lines(text))
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            var time = Get(root, "Timestamp") is { } t && DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.None, out var ts)
                ? ts.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " "
                : "";
            builder.Append(time).Append(Get(root, "LogLevel") ?? "").Append(' ')
                .Append(Get(root, "Category") ?? "").Append(": ").Append(Get(root, "Message") ?? "").Append('\n');
            if (Get(root, "Exception") is { Length: > 0 } exception)
            {
                builder.Append(exception).Append('\n');
            }
        }

        return builder.Length == 0 ? "(nothing logged)" : builder.ToString().TrimEnd();
    }

    // newline-delimited JSON, or JSON text sequences (RFC 7464, as dotnet-monitor's livemetrics sends: each record
    // starts with the RS character, 0x1E)
    private static IEnumerable<string> Lines(string text) =>
        text.Split(['\n', '\u001e'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l.StartsWith('{'));

    private static string? Get(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString() : null;
}
