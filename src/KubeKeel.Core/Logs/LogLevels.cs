using System.Text.RegularExpressions;

namespace KubeKeel.Logs;

/// <summary>A log line's severity, as far as it can be told from the text. Ordered, so "Warning or worse" is a comparison.</summary>
public enum LogLevel
{
    /// <summary>No level found (plain output, or a continuation line such as a stack trace's).</summary>
    Unknown = 0,
    Debug,
    Info,
    Warning,
    Error
}

/// <summary>
/// Works out a line's level from the common formats: klog (<c>E1129 10:00:00</c>), .NET console (<c>fail:</c>),
/// structured fields (<c>level=error</c>, <c>"level":"warn"</c>, <c>"severity":"ERROR"</c>, Serilog's <c>"@l"</c>), and
/// a level word near the start (<c>2025-01-01 ERROR ...</c>, <c>[warn]</c>). Words later in a line ("no error found")
/// don't count, so ordinary messages aren't mistaken for errors.
/// </summary>
public static partial class LogLevels
{
    // only the start of a line is looked at for a bare level word: that's where loggers put it
    private const int PrefixLength = 80;

    public static LogLevel Detect(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return LogLevel.Unknown;
        }

        // klog / glog: a level letter and the date, e.g. "E1129 10:00:00.123456 ..."
        if (text.Length > 5 && text[0] is 'I' or 'W' or 'E' or 'F' && char.IsAsciiDigit(text[1]) && char.IsAsciiDigit(text[2])
            && char.IsAsciiDigit(text[3]) && char.IsAsciiDigit(text[4]) && (text.Length == 5 || text[5] == ' '))
        {
            return text[0] switch { 'I' => LogLevel.Info, 'W' => LogLevel.Warning, _ => LogLevel.Error };
        }

        // a structured field anywhere in the line (JSON keeps it wherever the logger put it)
        if (Field().Match(text) is { Success: true } field && FromWord(field.Groups["level"].Value) is var fromField and not LogLevel.Unknown)
        {
            return fromField;
        }

        var prefix = text.Length > PrefixLength ? text[..PrefixLength] : text;

        // .NET console logger: "fail: Namespace.Category[0]"
        if (DotNet().Match(prefix) is { Success: true } dotnet)
        {
            return dotnet.Groups["level"].Value switch
            {
                "trce" or "dbug" => LogLevel.Debug,
                "info" => LogLevel.Info,
                "warn" => LogLevel.Warning,
                _ => LogLevel.Error
            };
        }

        if (Word().Match(prefix) is { Success: true } word)
        {
            return FromWord(word.Groups["level"].Value);
        }

        return LogLevel.Unknown;
    }

    private static LogLevel FromWord(string word) => word.ToLowerInvariant() switch
    {
        "trace" or "debug" or "dbug" or "trce" or "verbose" or "d" or "v" => LogLevel.Debug,
        "info" or "information" or "notice" or "i" => LogLevel.Info,
        "warn" or "warning" or "w" => LogLevel.Warning,
        "error" or "err" or "fatal" or "critical" or "crit" or "panic" or "severe" or "alert" or "emergency" or "e" or "f" => LogLevel.Error,
        _ => LogLevel.Unknown
    };

    // level=error, lvl=warn, "level":"info", "severity": "ERROR", "@l":"Warning", loglevel=debug
    [GeneratedRegex("""(?:^|[\s,{"])(?:level|lvl|severity|loglevel|log\.level|@l)"?\s*[=:]\s*"?(?<level>[A-Za-z]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Field();

    [GeneratedRegex(@"^\s*(?<level>trce|dbug|info|warn|fail|crit):\s", RegexOptions.CultureInvariant)]
    private static partial Regex DotNet();

    // an upper-case level word, or any case inside brackets: "ERROR", "[warn]", "<Info>"
    [GeneratedRegex(@"(?:\b(?<level>TRACE|DEBUG|INFO|NOTICE|WARN|WARNING|ERROR|ERR|FATAL|CRITICAL|CRIT|PANIC|SEVERE)\b)|(?:[\[<](?<level>(?i:trace|debug|info|notice|warn|warning|error|err|fatal|critical|crit|panic))[\]>])",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex Word();
}
