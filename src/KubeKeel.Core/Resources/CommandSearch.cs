namespace KubeKeel.Resources;

/// <summary>
/// Matching for the command palette (Ctrl+K), like VS Code's: every word typed must appear in a command's title or
/// keywords, and the best matches come first: the title starting with what's typed, then a word in it starting
/// with it, then anywhere in the title, then only in the keywords.
/// </summary>
public static class CommandSearch
{
    public static IReadOnlyList<T> Match<T>(IEnumerable<T> commands, string query, Func<T, string> title,
        Func<T, IEnumerable<string>>? keywords = null, int max = 50)
    {
        var text = query.Trim();
        if (text.Length == 0)
        {
            return [];
        }

        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return commands
            .Select(command =>
            {
                var name = title(command);
                var extra = keywords?.Invoke(command) ?? [];
                return (Command: command, Name: name, Score: Score(name, extra.ToList(), text, words));
            })
            .Where(m => m.Score >= 0)
            .OrderBy(m => m.Score)
            .ThenBy(m => m.Name.Length)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .Select(m => m.Command)
            .ToList();
    }

    // lower is better; -1: no match
    private static int Score(string title, IReadOnlyList<string> keywords, string text, string[] words)
    {
        foreach (var word in words)
        {
            if (!title.Contains(word, StringComparison.OrdinalIgnoreCase)
                && !keywords.Any(k => k.Contains(word, StringComparison.OrdinalIgnoreCase)))
            {
                return -1;
            }
        }

        if (title.Equals(text, StringComparison.OrdinalIgnoreCase)) return 0;
        if (title.StartsWith(text, StringComparison.OrdinalIgnoreCase)) return 1;
        if (title.Split(' ', ':', '/', '(', '-').Any(w => w.StartsWith(words[0], StringComparison.OrdinalIgnoreCase))) return 2;
        if (keywords.Any(k => k.Equals(text, StringComparison.OrdinalIgnoreCase))) return 2; // "po", "deploy"
        if (title.Contains(text, StringComparison.OrdinalIgnoreCase)) return 3;
        return 4;
    }
}
