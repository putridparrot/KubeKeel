using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace KubePilot.Editing;

/// <summary>A YAML syntax error, with the 1-based position it was found at.</summary>
public sealed class YamlParseException(string message, long line, long column, Exception? inner = null)
    : Exception(message, inner)
{
    public long Line { get; } = line;
    public long Column { get; } = column;
}

/// <summary>
/// Converts YAML (one or more documents) to JSON nodes using YAML 1.2 core-schema typing: quoted scalars are
/// strings; plain scalars become null/bool/number when they look like one, otherwise strings.
/// </summary>
public static partial class YamlJson
{
    /// <summary>Parses every non-empty document in the text.</summary>
    /// <exception cref="YamlParseException">The text isn't valid YAML.</exception>
    public static IReadOnlyList<JsonNode?> ParseDocuments(string yaml)
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (YamlException e)
        {
            var message = e.InnerException is YamlException inner ? inner.Message : e.Message;
            throw new YamlParseException($"{message} (line {e.Start.Line}, column {e.Start.Column})", e.Start.Line, e.Start.Column, e);
        }
        catch (InvalidOperationException e)
        {
            // YamlDotNet's parser can fail this way (no position) on some malformed input, e.g. an unclosed
            // multi-line flow sequence. Report where parsing last succeeded so the user knows where to look.
            var (line, column) = LastGoodPosition(yaml);
            throw new YamlParseException(
                $"The YAML couldn't be parsed after line {line}; check for an unclosed bracket or quote.", line, column, e);
        }

        return stream.Documents
            .Select(d => Convert(d.RootNode))
            .Where(n => n is not null)
            .ToList();
    }

    /// <summary>Parses text that must contain exactly one document.</summary>
    /// <exception cref="YamlParseException">Not valid YAML, or not exactly one document.</exception>
    public static JsonNode? ParseSingle(string yaml)
    {
        var documents = ParseDocuments(yaml);
        return documents.Count switch
        {
            1 => documents[0],
            0 => throw new YamlParseException("The YAML is empty.", 1, 1),
            _ => throw new YamlParseException($"Expected one YAML document but found {documents.Count}.", 1, 1)
        };
    }

    private static (long Line, long Column) LastGoodPosition(string yaml)
    {
        var parser = new Parser(new StringReader(yaml));
        Mark last = Mark.Empty;
        try
        {
            while (parser.MoveNext())
            {
                if (parser.Current is { } current)
                {
                    last = current.End;
                }
            }
        }
        catch (Exception)
        {
            // expected: this is how we find the failure point
        }

        return (Math.Max(1, last.Line), Math.Max(1, last.Column));
    }

    private static JsonNode? Convert(YamlNode? node) => node switch
    {
        YamlMappingNode mapping => ConvertMapping(mapping),
        YamlSequenceNode sequence => new JsonArray(sequence.Children.Select(Convert).ToArray()),
        YamlScalarNode scalar => ConvertScalar(scalar),
        _ => null
    };

    private static JsonObject ConvertMapping(YamlMappingNode mapping)
    {
        var result = new JsonObject();
        foreach (var (key, value) in mapping.Children)
        {
            var name = key is YamlScalarNode scalarKey ? scalarKey.Value ?? string.Empty : key.ToString();
            if (result.ContainsKey(name))
            {
                throw new YamlParseException($"Duplicate key '{name}' (line {key.Start.Line}, column {key.Start.Column})", key.Start.Line, key.Start.Column);
            }

            result[name] = Convert(value);
        }

        return result;
    }

    private static JsonNode? ConvertScalar(YamlScalarNode scalar)
    {
        var value = scalar.Value ?? string.Empty;
        var tag = scalar.Tag.IsEmpty ? null : scalar.Tag.Value;

        if (tag is not null)
        {
            if (tag.EndsWith(":str", StringComparison.Ordinal) || tag == "!!str") return JsonValue.Create(value);
            if (tag.EndsWith(":int", StringComparison.Ordinal) || tag == "!!int") return ParseNumber(value) ?? JsonValue.Create(value);
            if (tag.EndsWith(":float", StringComparison.Ordinal) || tag == "!!float") return ParseNumber(value) ?? JsonValue.Create(value);
            if (tag.EndsWith(":bool", StringComparison.Ordinal) || tag == "!!bool") return JsonValue.Create(value.Equals("true", StringComparison.OrdinalIgnoreCase));
            if (tag.EndsWith(":null", StringComparison.Ordinal) || tag == "!!null") return null;
        }

        if (scalar.Style is not (ScalarStyle.Plain or ScalarStyle.Any))
        {
            return JsonValue.Create(value); // quoted, literal (|) or folded (>) is always a string
        }

        return value switch
        {
            "" or "~" or "null" or "Null" or "NULL" => null,
            "true" or "True" or "TRUE" => JsonValue.Create(true),
            "false" or "False" or "FALSE" => JsonValue.Create(false),
            _ => ParseNumber(value) ?? JsonValue.Create(value)
        };
    }

    private static JsonNode? ParseNumber(string value)
    {
        if (IntegerPattern().IsMatch(value))
        {
            if (long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return JsonValue.Create(l);
            if (decimal.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var big)) return JsonValue.Create(big);
        }

        if (value.StartsWith("0x", StringComparison.Ordinal) &&
            long.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex))
        {
            return JsonValue.Create(hex);
        }

        if (value.StartsWith("0o", StringComparison.Ordinal) && value.Length > 2 && value[2..].All(c => c is >= '0' and <= '7'))
        {
            return JsonValue.Create(System.Convert.ToInt64(value[2..], 8));
        }

        if (FloatPattern().IsMatch(value) &&
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d))
        {
            return JsonValue.Create(d);
        }

        return null; // .inf/.nan and anything else stay strings (JSON can't represent them)
    }

    [GeneratedRegex(@"^[-+]?[0-9]+$")]
    private static partial Regex IntegerPattern();

    [GeneratedRegex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$")]
    private static partial Regex FloatPattern();
}
