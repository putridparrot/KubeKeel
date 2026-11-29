using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace KubeKeel.Changes;

/// <summary>One change KubeKeel made to a cluster.</summary>
/// <param name="Verb">"patch", "create", "delete", or a helm command ("helm rollback").</param>
/// <param name="Path">The API path (or, for helm, the release).</param>
/// <param name="Body">What was sent (null for a Secret: its contents aren't kept).</param>
/// <param name="Before">The object as it was just before (YAML-able JSON; null when new, unreadable, or a Secret).</param>
/// <param name="Undo">A patch that reverses it (a strategic merge or merge patch), when one can be worked out.</param>
public sealed record ChangeEntry(
    string Id,
    DateTimeOffset Time,
    string Context,
    string Verb,
    string Path,
    string What,
    string? ContentType,
    string? Body,
    string? Before,
    string? Undo)
{
    /// <summary>Set once it has been undone (from the change log page).</summary>
    public DateTimeOffset? UndoneAt { get; init; }
}

/// <summary>
/// Everything KubeKeel changes in a cluster, newest first, kept in a file (JSON lines) so it outlasts the session:
/// what, where and when, what it looked like before, and how to undo it where that can be worked out. Secrets'
/// contents are never written to it.
/// </summary>
public sealed partial class ChangeLog
{
    /// <summary>The newest entries kept; older ones are dropped as the file is rewritten.</summary>
    public const int MaxEntries = 500;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly string? _file;
    private readonly Lock _lock = new();
    private readonly List<ChangeEntry> _entries;

    /// <param name="file">Where to keep it; null keeps it in memory only.</param>
    public ChangeLog(string? file)
    {
        _file = file;
        _entries = Read(file);
    }

    public event EventHandler? Changed;

    public IReadOnlyList<ChangeEntry> Entries
    {
        get { lock (_lock) { return _entries.ToList(); } }
    }

    public ChangeEntry Record(string context, string verb, string path, string? contentType, string? body, string? before, string? undo)
    {
        var secret = IsSecret(path, body);
        var entry = new ChangeEntry(Guid.NewGuid().ToString("N")[..12], DateTimeOffset.UtcNow, context, verb, path, Describe(verb, path, body),
            contentType,
            secret ? null : body,
            secret ? null : before,
            undo);

        lock (_lock)
        {
            _entries.Insert(0, entry);
            if (_entries.Count > MaxEntries)
            {
                _entries.RemoveRange(MaxEntries, _entries.Count - MaxEntries);
            }

            Save();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return entry;
    }

    public void MarkUndone(string id)
    {
        lock (_lock)
        {
            var index = _entries.FindIndex(e => e.Id == id);
            if (index >= 0)
            {
                _entries[index] = _entries[index] with { UndoneAt = DateTimeOffset.UtcNow };
                Save();
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            Save();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ---------- describing a change ----------

    [GeneratedRegex(@"^/apis?(?:/(?<group>[^/]+))?/(?<version>v[^/]+)(?:/namespaces/(?<ns>[^/?]+))?(?:/(?<plural>[^/?]+))?(?:/(?<name>[^/?]+))?(?:/(?<sub>[^/?]+))?")]
    private static partial Regex ApiPath();

    /// <summary>"patch deployments shop/web", "create pods kube-system/node-debug-x", "delete namespaces old".</summary>
    public static string Describe(string verb, string path, string? body)
    {
        var m = ApiPath().Match(path.Split('?')[0]);
        if (!m.Success)
        {
            return $"{verb} {path}";
        }

        var ns = m.Groups["ns"].Success ? m.Groups["ns"].Value : null;
        var plural = m.Groups["plural"].Success ? m.Groups["plural"].Value : null;
        var name = m.Groups["name"].Success ? m.Groups["name"].Value : null;
        var sub = m.Groups["sub"].Success ? m.Groups["sub"].Value : null;

        if (plural is null && ns is not null)
        {
            (plural, name) = ("namespaces", ns); // the Namespace object itself
            ns = null;
        }

        name ??= NameIn(body);
        var target = name is null ? plural : ns is null ? $"{plural} {name}" : $"{plural} {ns}/{name}";
        return $"{verb} {target}{(sub is null ? "" : $" ({sub})")}";
    }

    private static string? NameIn(string? body)
    {
        try
        {
            return body is null ? null : JsonNode.Parse(body)?["metadata"]?["name"]?.GetValue<string>();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>A Secret's contents are never kept: by its path, or (a create, or Apply YAML) the body's kind.</summary>
    public static bool IsSecret(string path, string? body)
    {
        if (path.Contains("/secrets", StringComparison.Ordinal))
        {
            return true;
        }

        if (body is null)
        {
            return false;
        }

        try
        {
            return JsonNode.Parse(body)?["kind"]?.GetValue<string>() == "Secret";
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            // YAML (server-side apply): look for the kind line
            return Regex.IsMatch(body, @"(?m)^kind:\s*Secret\s*$");
        }
    }

    // ---------- the file ----------

    private static List<ChangeEntry> Read(string? file)
    {
        var entries = new List<ChangeEntry>();
        if (file is null || !File.Exists(file))
        {
            return entries;
        }

        try
        {
            foreach (var line in File.ReadLines(file))
            {
                try
                {
                    if (line.Length > 0 && JsonSerializer.Deserialize<ChangeEntry>(line, Json) is { } entry)
                    {
                        entries.Add(entry);
                    }
                }
                catch (JsonException)
                {
                    // a damaged line (the app stopped mid-write): skip it
                }
            }
        }
        catch (IOException)
        {
        }

        return entries;
    }

    private void Save()
    {
        if (_file is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllLines(_file, _entries.Select(e => JsonSerializer.Serialize(e, Json)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // keep working with the log in memory
        }
    }
}
