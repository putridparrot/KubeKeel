using System.Text;

namespace KubePilot.Clusters;

/// <summary>Splits a user's custom command line into the program and its arguments (no shell involved).</summary>
public static class CommandLine
{
    /// <summary>
    /// Splits on spaces, keeping "double-quoted" parts together (quotes removed), e.g.
    /// <c>"C:\Program Files\Alacritty\alacritty.exe" -e pwsh</c> → [C:\Program Files\Alacritty\alacritty.exe, -e, pwsh].
    /// </summary>
    public static IReadOnlyList<string> Split(string commandLine)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var inPart = false;

        foreach (var c in commandLine)
        {
            if (c == '"')
            {
                quoted = !quoted;
                inPart = true;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (inPart)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                    inPart = false;
                }
            }
            else
            {
                current.Append(c);
                inPart = true;
            }
        }

        if (inPart)
        {
            parts.Add(current.ToString());
        }

        return parts;
    }

    /// <summary>The parts with {kubeconfig}, {title} and {banner} filled in.</summary>
    public static IReadOnlyList<string> Expand(IReadOnlyList<string> parts, string kubeconfig, string title, string banner) =>
        parts.Select(p => p.Replace("{kubeconfig}", kubeconfig).Replace("{title}", title).Replace("{banner}", banner)).ToList();
}
