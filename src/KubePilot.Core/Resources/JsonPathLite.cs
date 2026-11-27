using System.Globalization;
using System.Text.Json;

namespace KubePilot.Resources;

/// <summary>
/// The subset of Kubernetes JSONPath used by CRD additionalPrinterColumns:
/// <c>.a.b</c>, <c>['a.b']</c>, <c>[0]</c>, <c>[-1]</c>, <c>[*]</c> and filters such as
/// <c>[?(@.type=="Ready")]</c> (==, != or bare existence). Optional <c>$</c> and <c>{ }</c> wrappers are accepted.
/// </summary>
public static class JsonPathLite
{
    public static IReadOnlyList<JsonElement> Evaluate(JsonElement root, string path)
    {
        var expression = path.Trim();
        if (expression.StartsWith('{') && expression.EndsWith('}'))
        {
            expression = expression[1..^1].Trim();
        }

        if (expression.StartsWith('$'))
        {
            expression = expression[1..];
        }

        IReadOnlyList<JsonElement> current = [root];
        var i = 0;
        while (i < expression.Length && current.Count > 0)
        {
            switch (expression[i])
            {
                case '.':
                {
                    i++;
                    var start = i;
                    while (i < expression.Length && expression[i] is not ('.' or '['))
                    {
                        i++;
                    }

                    var name = expression[start..i];
                    current = name.Length == 0 ? current : Child(current, name);
                    break;
                }

                case '[':
                {
                    var end = FindClosingBracket(expression, i);
                    var inner = expression[(i + 1)..end].Trim();
                    current = Bracket(current, inner);
                    i = end + 1;
                    break;
                }

                default:
                    throw new FormatException($"Unsupported JSONPath '{path}' at position {i}.");
            }
        }

        return current;
    }

    /// <summary>The matches rendered as text the way kubectl prints a column (multiple matches comma-separated).</summary>
    public static string? EvaluateText(JsonElement root, string path)
    {
        var results = Evaluate(root, path);
        if (results.Count == 0)
        {
            return null;
        }

        return string.Join(",", results.Select(r => r.ValueKind switch
        {
            JsonValueKind.String => r.GetString(),
            JsonValueKind.Null => string.Empty,
            _ => r.GetRawText()
        }));
    }

    private static IReadOnlyList<JsonElement> Child(IReadOnlyList<JsonElement> nodes, string name) =>
        nodes.Where(n => n.ValueKind == JsonValueKind.Object && n.TryGetProperty(name, out _))
            .Select(n => n.GetProperty(name))
            .ToList();

    private static IReadOnlyList<JsonElement> Bracket(IReadOnlyList<JsonElement> nodes, string inner)
    {
        if (inner == "*")
        {
            return nodes.SelectMany(n => n.ValueKind switch
            {
                JsonValueKind.Array => n.EnumerateArray().ToList(),
                JsonValueKind.Object => n.EnumerateObject().Select(p => p.Value).ToList(),
                _ => []
            }).ToList();
        }

        if (inner.StartsWith('?'))
        {
            var filter = inner[1..].Trim();
            if (filter.StartsWith('(') && filter.EndsWith(')'))
            {
                filter = filter[1..^1].Trim();
            }

            return nodes.Where(n => n.ValueKind == JsonValueKind.Array)
                .SelectMany(n => n.EnumerateArray())
                .Where(item => Matches(item, filter))
                .ToList();
        }

        if (inner.Length >= 2 && inner[0] is '\'' or '"' && inner[^1] == inner[0])
        {
            return Child(nodes, inner[1..^1]);
        }

        if (int.TryParse(inner, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var index))
        {
            return nodes.Where(n => n.ValueKind == JsonValueKind.Array)
                .Select(n =>
                {
                    var length = n.GetArrayLength();
                    var actual = index < 0 ? length + index : index;
                    return actual >= 0 && actual < length ? n[actual] : (JsonElement?)null;
                })
                .OfType<JsonElement>()
                .ToList();
        }

        throw new FormatException($"Unsupported JSONPath subscript '[{inner}]'.");
    }

    // "@.a.b == 'x'", "@.a != 3", or "@.a" (exists and isn't false/null)
    private static bool Matches(JsonElement item, string filter)
    {
        var (op, index) = FindOperator(filter);
        var left = (op is null ? filter : filter[..index]).Trim();
        if (!left.StartsWith('@'))
        {
            throw new FormatException($"Unsupported JSONPath filter '{filter}'.");
        }

        var values = Evaluate(item, left[1..]);
        if (op is null)
        {
            return values.Any(v => v.ValueKind is not (JsonValueKind.False or JsonValueKind.Null));
        }

        var right = filter[(index + op.Length)..].Trim();
        var literal = right.Length >= 2 && right[0] is '\'' or '"' && right[^1] == right[0] ? right[1..^1] : right;
        var equal = values.Any(v => v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() == literal,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText() == literal,
            _ => false
        });

        return op == "==" ? equal : !equal;
    }

    private static (string? Op, int Index) FindOperator(string filter)
    {
        var quote = '\0';
        for (var i = 0; i < filter.Length - 1; i++)
        {
            var c = filter[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
            }
            else if ((c == '=' || c == '!') && filter[i + 1] == '=')
            {
                return (c == '=' ? "==" : "!=", i);
            }
        }

        return (null, -1);
    }

    private static int FindClosingBracket(string expression, int open)
    {
        var depth = 0;
        var quote = '\0';
        for (var i = open; i < expression.Length; i++)
        {
            var c = expression[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }

            switch (c)
            {
                case '\'' or '"':
                    quote = c;
                    break;
                case '[':
                    depth++;
                    break;
                case ']' when --depth == 0:
                    return i;
            }
        }

        throw new FormatException($"Unbalanced '[' in JSONPath '{expression}'.");
    }
}
