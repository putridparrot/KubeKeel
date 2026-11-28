using System.Text.RegularExpressions;

namespace KubePilot.Api;

/// <summary>Makes API server error messages readable for people.</summary>
public static partial class KubeApiMessages
{
    /// <summary>
    /// Strict field validation errors echo the entire patched object before the useful part
    /// ("... Invalid value: "{...huge JSON...}": strict decoding error: unknown field "spec.replcas""). Keep the
    /// useful part; also drop any other embedded JSON documents, which are never what the reader needs.
    /// </summary>
    public static string Simplify(string message)
    {
        const string strict = "strict decoding error:";
        var index = message.IndexOf(strict, StringComparison.Ordinal);
        if (index >= 0)
        {
            var detail = message[(index + strict.Length)..].Trim();
            return detail.StartsWith("unknown field", StringComparison.Ordinal)
                ? $"Unknown field{(detail.Contains(", unknown field", StringComparison.Ordinal) ? "s" : "")}: " +
                  string.Join(", ", UnknownField().Matches(detail).Select(m => m.Groups[1].Value)) +
                  " (check the spelling and indentation)"
                : $"Invalid field: {detail}";
        }

        return EmbeddedJson().Replace(message, "Invalid value: <object>:");
    }

    [GeneratedRegex("unknown field \"([^\"]+)\"")]
    private static partial Regex UnknownField();

    // Invalid value: "{ ... }": (the JSON is itself quoted, with escaped quotes inside)
    [GeneratedRegex("""Invalid value: "\{(?:[^"\\]|\\.)*\}":""")]
    private static partial Regex EmbeddedJson();
}
