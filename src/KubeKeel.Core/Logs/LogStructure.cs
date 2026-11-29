using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KubeKeel.Logs;

/// <summary>
/// Whether a line continues the one before it from the same container: a stack trace's frames, an exception's
/// "Caused by:", the indented lines of a multi-line message. Kept with that line, so filtering by level, searching
/// and hiding treat a whole exception as one entry.
/// </summary>
public static partial class LogContinuation
{
    /// <summary>How far apart (by the kubelet's timestamps) a line and its continuation can be.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Whether <paramref name="text"/> (without its timestamp) continues the line before it. The caller checks the
    /// two are from the same container and close in time (<see cref="MaxGap"/>).
    /// </summary>
    public static bool IsContinuation(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || LogLevels.Detect(text) != LogLevel.Unknown)
        {
            return false; // a line with its own level starts a new entry
        }

        if (text[0] is ' ' or '\t')
        {
            return true; // stack frames, .NET console message lines, indented multi-line messages
        }

        if (text.StartsWith("at ", StringComparison.Ordinal) || text.StartsWith("Caused by: ", StringComparison.Ordinal)
            || text.StartsWith("Suppressed: ", StringComparison.Ordinal) || text.StartsWith("--- End of", StringComparison.Ordinal))
        {
            return true;
        }

        // unindented, but part of the error just logged: Java's "java.lang.IllegalStateException: boom" under its
        // ERROR line, Python's "Traceback (most recent call last):" and its closing "ValueError: bad input"
        return ExceptionLine().IsMatch(text) || text.StartsWith("Traceback (most recent call last)", StringComparison.Ordinal);
    }

    // "java.lang.IllegalStateException: boom", "ValueError: bad input", "requests.exceptions.ConnectionError: ...",
    // "KeyboardInterrupt": a (dotted) name ending in Error/Exception/..., then a colon or the end of the line
    [GeneratedRegex(@"^[A-Za-z_][\w.$]*(?:Error|Exception|Exit|Interrupt)(?::|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ExceptionLine();
}

/// <summary>A JSON log line's fields (nested objects flattened to dotted keys), and its message.</summary>
public sealed class StructuredLog
{
    // the usual names for the message (zap, logrus, bunyan, pino, Serilog's compact JSON, ECS, Docker's json-file)
    private static readonly string[] MessageKeys = ["msg", "message", "@m", "@mt", "log", "event", "MessageTemplate", "Message"];

    private StructuredLog(IReadOnlyList<KeyValuePair<string, string>> fields, string? message)
    {
        Fields = fields;
        Message = message;
    }

    public IReadOnlyList<KeyValuePair<string, string>> Fields { get; }

    /// <summary>The line's message field, if it has one.</summary>
    public string? Message { get; }

    public string? this[string key] =>
        Fields.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase)) is { Key: not null } field ? field.Value : null;

    /// <summary>The fields of a line that is a JSON object; null for anything else.</summary>
    public static StructuredLog? TryParse(string text)
    {
        var trimmed = text.AsSpan().Trim();
        if (trimmed.Length < 2 || trimmed[0] != '{' || trimmed[^1] != '}')
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            var fields = new List<KeyValuePair<string, string>>();
            Flatten(document.RootElement, prefix: null, fields);

            var message = MessageKeys
                .Select(key => fields.FirstOrDefault(f => f.Key == key))
                .FirstOrDefault(f => f.Key is not null && f.Value.Length > 0).Value;
            return new StructuredLog(fields, message);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Flatten(JsonElement element, string? prefix, List<KeyValuePair<string, string>> fields)
    {
        foreach (var property in element.EnumerateObject())
        {
            var key = prefix is null ? property.Name : $"{prefix}.{property.Name}";
            switch (property.Value.ValueKind)
            {
                case JsonValueKind.Object:
                    Flatten(property.Value, key, fields);
                    break;
                case JsonValueKind.String:
                    fields.Add(new(key, property.Value.GetString() ?? string.Empty));
                    break;
                default:
                    fields.Add(new(key, property.Value.GetRawText())); // numbers, booleans, null, arrays as written
                    break;
            }
        }
    }
}

/// <summary>
/// A search on a JSON line's field: <c>traceId=abc</c>, <c>status&gt;=500</c>, <c>user!=bob</c>, <c>path~/api</c>
/// (contains). Numbers compare as numbers; everything else ignores case.
/// </summary>
public sealed partial record LogFieldQuery(string Key, string Operator, string Value)
{
    public static bool TryParse(string text, out LogFieldQuery query)
    {
        query = null!;
        if (Pattern().Match(text.Trim()) is not { Success: true } match)
        {
            return false;
        }

        query = new LogFieldQuery(match.Groups["key"].Value, match.Groups["op"].Value, match.Groups["value"].Value.Trim().Trim('"'));
        return true;
    }

    public bool Matches(StructuredLog? log)
    {
        if (log?[Key] is not { } actual)
        {
            return false;
        }

        var numbers = double.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
                      & double.TryParse(Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var b);
        return Operator switch
        {
            "=" => numbers ? a == b : string.Equals(actual, Value, StringComparison.OrdinalIgnoreCase),
            "!=" => numbers ? a != b : !string.Equals(actual, Value, StringComparison.OrdinalIgnoreCase),
            "~" => actual.Contains(Value, StringComparison.OrdinalIgnoreCase),
            ">" => numbers ? a > b : string.Compare(actual, Value, StringComparison.OrdinalIgnoreCase) > 0,
            ">=" => numbers ? a >= b : string.Compare(actual, Value, StringComparison.OrdinalIgnoreCase) >= 0,
            "<" => numbers ? a < b : string.Compare(actual, Value, StringComparison.OrdinalIgnoreCase) < 0,
            "<=" => numbers ? a <= b : string.Compare(actual, Value, StringComparison.OrdinalIgnoreCase) <= 0,
            _ => false
        };
    }

    // a single key (no spaces, so ordinary searches with "=" in a sentence aren't taken for one), an operator, a value
    [GeneratedRegex(@"^(?<key>[A-Za-z_@][\w.@-]*)(?<op>!=|>=|<=|=|>|<|~)(?<value>\S.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
