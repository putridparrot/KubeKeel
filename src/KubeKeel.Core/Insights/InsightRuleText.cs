using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace KubeKeel.Insights;

/// <summary>
/// A rule's YAML as it was written, so it can be shown, and copied into the user's folder to change: each rule's own
/// text from its file (comments and block text kept), and a copy of one under a new id.
/// </summary>
public static partial class InsightRuleText
{
    /// <summary>
    /// The text of each rule in a rule file, in order: a file of one rule is all of it; under <c>rules:</c>, each
    /// item, un-indented to stand on its own. Null when the file isn't a single YAML mapping.
    /// </summary>
    public static IReadOnlyList<string>? Split(string yaml)
    {
        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (Exception e) when (e is YamlException or InvalidOperationException)
        {
            return null;
        }

        if (stream.Documents.Count != 1 || stream.Documents[0].RootNode is not YamlMappingNode root)
        {
            return null;
        }

        var lines = yaml.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        return root.Children.TryGetValue(new YamlScalarNode("rules"), out var rules) && rules is YamlSequenceNode list
            ? list.Children.Select(item => Slice(lines, item)).ToList()
            : [TrimEnd(lines)];
    }

    // YamlDotNet's nodes don't say where a mapping ends, but indentation does: a block mapping runs until a line (not
    // blank, not a comment) indented less than its keys, which is the next item's "-" or a key of the file's own.
    // Each line loses the item's indentation, so the rule stands on its own.
    private static string Slice(List<string> lines, YamlNode item)
    {
        var first = (int)item.Start.Line - 1;
        var indent = (int)item.Start.Column - 1;
        var own = new List<string> { lines[first][indent..] };

        if (item is YamlMappingNode)
        {
            for (var i = first + 1; i < lines.Count; i++)
            {
                var line = lines[i];
                var spaces = line.Length - line.TrimStart(' ').Length;
                var content = line.TrimStart();
                if (content.Length > 0 && !content.StartsWith('#') && spaces < indent)
                {
                    break;
                }

                own.Add(line[Math.Min(spaces, indent)..]);
            }
        }

        return TrimEnd(own);
    }

    // blank lines and comments after the rule belong to what follows it (the next rule's heading, say)
    private static string TrimEnd(List<string> lines)
    {
        while (lines.Count > 0 && (string.IsNullOrWhiteSpace(lines[^1]) || lines[^1].TrimStart().StartsWith('#')))
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return string.Join('\n', lines) + "\n";
    }

    /// <summary>
    /// <paramref name="ruleYaml"/> (one rule, as <see cref="Split"/> gives it) under <paramref name="newId"/>, its
    /// title marked as a copy. Null if its id isn't a plain top-level <c>id:</c> line to change.
    /// </summary>
    public static string? AsCopy(string ruleYaml, string newId)
    {
        if (!IdLine().IsMatch(ruleYaml))
        {
            return null;
        }

        var copy = IdLine().Replace(ruleYaml, $"id: {newId}", 1);

        // only a plain one-line title: a quoted, block or commented one is left as it is
        return TitleLine().Replace(copy, m => m.Groups[1].Value is var title && title.Length > 0 && !"\"'|>".Contains(title[0]) && !title.Contains(" #")
            ? $"title: {title} (copy)"
            : m.Value, 1);
    }

    /// <summary><paramref name="id"/>-copy, or -copy-2, -copy-3... whichever isn't <paramref name="taken"/>.</summary>
    public static string CopyId(string id, Func<string, bool> taken)
    {
        var candidate = $"{id}-copy";
        for (var n = 2; taken(candidate); n++)
        {
            candidate = $"{id}-copy-{n}";
        }

        return candidate;
    }

    /// <summary>A file name for a rule in <paramref name="folder"/>: its id (made safe), with -2, -3... if that file exists.</summary>
    public static string NewFilePath(string folder, string id)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new StringBuilder(id.Length);
        foreach (var c in id)
        {
            name.Append(invalid.Contains(c) || char.IsWhiteSpace(c) ? '-' : c);
        }

        var path = Path.Combine(folder, $"{name}.yaml");
        for (var n = 2; File.Exists(path); n++)
        {
            path = Path.Combine(folder, $"{name}-{n}.yaml");
        }

        return path;
    }

    [GeneratedRegex(@"^id:[^\r\n]*", RegexOptions.Multiline)]
    private static partial Regex IdLine();

    [GeneratedRegex(@"^title:[ \t]*([^\r\n]*?)[ \t]*(?=\r?$)", RegexOptions.Multiline)]
    private static partial Regex TitleLine();
}
