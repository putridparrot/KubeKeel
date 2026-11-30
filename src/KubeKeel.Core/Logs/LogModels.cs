using System.Globalization;

namespace KubeKeel.Logs;

/// <summary>One container's log: the unit a log stream is opened for.</summary>
/// <param name="Context">The kubeconfig context it's in; null for the session's own (single-cluster use).</param>
public sealed record LogTarget(string Namespace, string Pod, string Container, string? Context = null)
{
    public string Label => $"{Pod}/{Container}";
}

/// <summary>
/// Where the Logs page looks for pods: a context and a namespace in it (null for all its namespaces). Several of
/// these make one timeline across namespaces and clusters.
/// </summary>
public sealed record LogScope(string Context, string? Namespace)
{
    /// <summary>"dev / apps", or "dev / all namespaces".</summary>
    public string Label => $"{Context} / {Namespace ?? "all namespaces"}";

    /// <summary>
    /// The scopes with repeats and ones already covered removed: a context's "all namespaces" covers its single
    /// namespaces. Order is kept.
    /// </summary>
    public static IReadOnlyList<LogScope> Normalise(IEnumerable<LogScope> scopes)
    {
        var list = scopes.Distinct().ToList();
        var whole = list.Where(s => s.Namespace is null).Select(s => s.Context).ToHashSet(StringComparer.Ordinal);
        return list.Where(s => s.Namespace is null || !whole.Contains(s.Context)).ToList();
    }

    /// <summary>True when a pod in <paramref name="context"/>/<paramref name="ns"/> is in this scope.</summary>
    public bool Contains(string context, string? ns) => Context == context && (Namespace is null || Namespace == ns);
}

/// <param name="Sequence">Arrival order; breaks ties between lines with the same timestamp.</param>
/// <param name="Timestamp">The kubelet's timestamp for the line (logs are always requested with timestamps).</param>
/// <param name="TimestampText">The timestamp as sent, for display.</param>
public sealed record LogLine(long Sequence, DateTimeOffset? Timestamp, string? TimestampText, string Text, LogTarget Source)
{
    /// <summary>
    /// Worked out once, when the line arrives (filtering and colouring use it on every render). A continuation
    /// line takes its entry's level, so a stack trace shows with its error.
    /// </summary>
    public LogLevel Level { get; init; } = LogLevels.Detect(Text);

    /// <summary>The entry this line belongs to: its own <see cref="Sequence"/>, or the first line's for a continuation.</summary>
    public long Entry { get; init; } = Sequence;

    /// <summary>Continues the line before it from the same container (a stack frame, "Caused by:", ...).</summary>
    public bool IsContinuation => Entry != Sequence;

    private StructuredLog? _structured;
    private bool _parsed;

    /// <summary>The fields of a JSON line, parsed on first use; null for anything else.</summary>
    public StructuredLog? Structured
    {
        get
        {
            if (!_parsed)
            {
                _structured = StructuredLog.TryParse(Text);
                _parsed = true;
            }

            return _structured;
        }
    }

    // equality by what the line is, not by whether its JSON has been parsed yet
    public bool Equals(LogLine? other) =>
        other is not null && Sequence == other.Sequence && Timestamp == other.Timestamp && Text == other.Text
        && Source == other.Source && Entry == other.Entry && Level == other.Level;

    public override int GetHashCode() => HashCode.Combine(Sequence, Text, Source);
}

public sealed record LogOptions
{
    /// <summary>How many existing lines to fetch per container when a stream first opens (ignored with <see cref="SinceSeconds"/>).</summary>
    public int TailLines { get; init; } = 500;

    /// <summary>Instead of a line count: fetch the lines written in the last this-many seconds (kubectl --since).</summary>
    public int? SinceSeconds { get; init; }

    /// <summary>Keep streaming new lines (kubectl -f).</summary>
    public bool Follow { get; init; } = true;

    /// <summary>The previous (crashed/restarted) container instance's logs (kubectl --previous). Never followed.</summary>
    public bool Previous { get; init; }
}

public enum LogStreamState
{
    Connecting,
    Streaming,

    /// <summary>The stream finished and won't be reopened (not following, or previous logs).</summary>
    Ended,

    /// <summary>The stream failed or the container stopped; retrying.</summary>
    Retrying
}

public sealed record LogStreamStatus(LogStreamState State, string? Message = null);

/// <summary>Parsing of kubelet log lines with timestamps ("2025-01-02T03:04:05.123456789Z message").</summary>
public static class LogLineParser
{
    public static (DateTimeOffset? Timestamp, string? TimestampText, string Text) Parse(string line)
    {
        var space = line.IndexOf(' ');
        var candidate = space > 0 ? line[..space] : line;

        if (candidate.Length >= 20 && candidate[4] == '-' && candidate[10] == 'T' && TryParseTimestamp(candidate, out var timestamp))
        {
            return (timestamp, candidate, space > 0 ? line[(space + 1)..] : string.Empty);
        }

        return (null, null, line);
    }

    // RFC 3339 with up to 9 fractional digits; .NET only parses 7, so trim the excess
    public static bool TryParseTimestamp(string text, out DateTimeOffset timestamp)
    {
        var normalized = text;
        var dot = text.IndexOf('.');
        if (dot > 0)
        {
            var end = dot + 1;
            while (end < text.Length && char.IsAsciiDigit(text[end]))
            {
                end++;
            }

            if (end - dot - 1 > 7)
            {
                normalized = text[..(dot + 8)] + text[end..];
            }
        }

        return DateTimeOffset.TryParse(normalized, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out timestamp);
    }

    public static string Format(DateTimeOffset timestamp) =>
        timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
}
