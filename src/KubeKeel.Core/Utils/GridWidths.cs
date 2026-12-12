namespace KubeKeel.Utils;

/// <summary>
/// Column sizes for the lists (CSS grid-template-columns tracks). Columns share the width, but none goes below what
/// its title and most of its values need, so a details panel beside a list squeezes it down to that and then the list
/// scrolls sideways, instead of every column being cut to "N…".
/// </summary>
public static class GridWidths
{
    private const double CharWidth = 7.5;   // average px per character of the grid's text
    private const int HeaderExtra = 60;     // a header's padding, sort arrow and resize handle
    private const int CellExtra = 28;       // a cell's padding
    private const int SampleSize = 300;     // enough values to size by

    /// <summary>
    /// A column's track: minmax(at least what the title and the 90th-percentile value need, a share of the rest).
    /// The 90th percentile, so one very long value doesn't widen the column for everyone.
    /// </summary>
    /// <param name="wide">The main column (the name): twice the share, and allowed a larger minimum.</param>
    /// <param name="longest">
    /// Fit the longest value, not the 90th percentile: for a cell holding a drop-down, which is as wide as its widest
    /// option whichever is chosen.
    /// </param>
    public static string Track(string title, IEnumerable<string?> values, bool wide = false, bool longest = false)
    {
        var lengths = values.Take(longest ? int.MaxValue : SampleSize).Select(v => v?.Length ?? 0).OrderBy(n => n).ToList();
        var typical = lengths.Count == 0 ? 0 : longest ? lengths[^1] : lengths[Math.Min(lengths.Count - 1, (int)(lengths.Count * 0.9))];
        var min = Math.Max((int)(title.Length * CharWidth) + HeaderExtra, (int)(typical * CharWidth) + CellExtra);
        return $"minmax({Math.Clamp(min, 64, wide || longest ? 320 : 220)}px, {(wide ? 2 : 1)}fr)";
    }

    /// <summary>The tracks joined into a grid-template-columns value; null entries (columns not shown) are skipped.</summary>
    public static string Template(params string?[] tracks) => string.Join(" ", tracks.Where(t => t is not null));
}
