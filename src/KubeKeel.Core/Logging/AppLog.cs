using System.Text;
using System.Text.RegularExpressions;

namespace KubeKeel.Logging;

/// <summary>
/// KubeKeel's own log: a file per day in ~/.kubekeel/logs (a week kept, each capped), so when something goes wrong
/// there's a record to look at, or to attach to an issue (Settings → Copy diagnostics). Warnings and errors (from
/// the app and from Blazor), start-up, and unhandled exceptions. Tokens and the home folder are blanked out.
/// </summary>
public sealed partial class AppLog
{
    public const int KeepDays = 7;
    public const long MaxFileBytes = 5 * 1024 * 1024;
    private const int RecentLines = 300;

    /// <summary>The app's log; in memory only until <see cref="Configure"/> gives it a folder.</summary>
    public static AppLog Instance { get; private set; } = new(null);

    /// <summary>Starts writing to files in <paramref name="folder"/> (and clears out old ones).</summary>
    public static AppLog Configure(string folder) => Instance = new AppLog(folder);

    private readonly Lock _lock = new();
    private readonly Queue<string> _recent = new();
    private readonly Func<DateTimeOffset> _clock;

    public AppLog(string? folder, Func<DateTimeOffset>? clock = null)
    {
        Folder = folder;
        _clock = clock ?? (() => DateTimeOffset.Now);
        if (folder is not null)
        {
            Prune(folder);
        }
    }

    /// <summary>Where the files go; null when only kept in memory.</summary>
    public string? Folder { get; }

    /// <summary>Today's file.</summary>
    public string? CurrentFile => Folder is null ? null : Path.Combine(Folder, $"kubekeel-{_clock():yyyyMMdd}.log");

    public void Info(string category, string message) => Write("INFO", category, message);
    public void Warn(string category, string message, Exception? exception = null) => Write("WARN", category, message, exception);
    public void Error(string category, string message, Exception? exception = null) => Write("ERROR", category, message, exception);

    public void Write(string level, string category, string message, Exception? exception = null)
    {
        var text = new StringBuilder()
            .Append(_clock().ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(' ')
            .Append(level.PadRight(5)).Append(' ')
            .Append(category).Append(": ")
            .Append(message);
        if (exception is not null)
        {
            text.Append('\n').Append(exception);
        }

        var line = Redact(text.ToString());
        lock (_lock)
        {
            foreach (var part in line.Split('\n'))
            {
                _recent.Enqueue(part);
                if (_recent.Count > RecentLines)
                {
                    _recent.Dequeue();
                }
            }

            Append(line);
        }
    }

    /// <summary>The last lines written this session (newest last).</summary>
    public IReadOnlyList<string> Recent(int lines)
    {
        lock (_lock)
        {
            return _recent.Skip(Math.Max(0, _recent.Count - lines)).ToList();
        }
    }

    private void Append(string line)
    {
        if (CurrentFile is not { } file)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Folder!);
            var info = new FileInfo(file);
            if (info.Exists && info.Length > MaxFileBytes)
            {
                return; // something is logging in a loop: today's file has enough of it
            }

            File.AppendAllText(file, line + Environment.NewLine);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // logging must never be what breaks the app
        }
    }

    private void Prune(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return;
            }

            var cutoff = _clock().AddDays(-KeepDays).UtcDateTime;
            foreach (var file in Directory.EnumerateFiles(folder, "kubekeel-*.log"))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ---------- keeping secrets (and who you are) out of it ----------

    [GeneratedRegex(@"(?i)(bearer\s+)[A-Za-z0-9\-_.~+/=]{8,}")]
    private static partial Regex BearerToken();

    [GeneratedRegex(@"(?i)(""?(?:token|password|secret|client-key-data|client-certificate-data|access_token|refresh_token)""?\s*[:=]\s*""?)[^""\s,}]{4,}")]
    private static partial Regex Credential();

    [GeneratedRegex(@"eyJ[A-Za-z0-9\-_]{10,}\.[A-Za-z0-9\-_]{10,}\.[A-Za-z0-9\-_]{10,}")]
    private static partial Regex Jwt();

    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Blanks out tokens, passwords, JWTs and key data, and shows the home folder as ~.</summary>
    public static string Redact(string text)
    {
        text = BearerToken().Replace(text, "$1[redacted]");
        text = Credential().Replace(text, "$1[redacted]");
        text = Jwt().Replace(text, "[redacted-jwt]");
        if (Home.Length > 3)
        {
            text = text.Replace(Home, "~", StringComparison.OrdinalIgnoreCase).Replace(Home.Replace('\\', '/'), "~", StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }
}
