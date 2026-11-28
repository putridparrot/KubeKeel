namespace KubePilot.Navigation;

/// <summary>One place in the back/forward history: the page's address and the context and namespace it was viewed in.</summary>
public sealed record HistoryEntry(string Url, string? Context, string? Namespace);

/// <summary>
/// The app's own back/forward list. Following a link or a nav item adds a step; picking a row only updates the current
/// step (so back goes to where you were before the link, not through every row you clicked). It also copes with the
/// WebView going back or forward by itself (mouse buttons, Alt+←): a visit to the previous or next step's address
/// moves to it instead of adding one.
/// </summary>
public sealed class NavigationHistory
{
    private readonly List<HistoryEntry> _entries = [];
    private readonly int _limit;
    private int _index = -1;
    private string? _goingTo;

    public NavigationHistory(int limit = 100) => _limit = limit;

    /// <summary>Raised when the list or the position in it changes.</summary>
    public event EventHandler? Changed;

    public bool CanGoBack => _index > 0;
    public bool CanGoForward => _index >= 0 && _index < _entries.Count - 1;
    public HistoryEntry? Current => _index >= 0 ? _entries[_index] : null;
    public HistoryEntry? Previous => CanGoBack ? _entries[_index - 1] : null;
    public HistoryEntry? Next => CanGoForward ? _entries[_index + 1] : null;

    /// <summary>The app arrived at <paramref name="url"/> (any navigation, including ours from <see cref="Back"/>).</summary>
    public void Visited(string url, string? context, string? ns)
    {
        if (_goingTo is not null && Same(url, _goingTo))
        {
            _goingTo = null; // the step Back/Forward already moved to
        }
        else if (Current is { } current && Same(url, current.Url))
        {
            return; // same address again (e.g. a link to the page you're on)
        }
        else if (Previous is { } previous && Same(url, previous.Url))
        {
            _index--; // the WebView went back by itself
        }
        else if (Next is { } next && Same(url, next.Url))
        {
            _index++;
        }
        else
        {
            _entries.RemoveRange(_index + 1, _entries.Count - _index - 1); // a new step drops the forward ones
            _entries.Add(new HistoryEntry(url, context, ns));
            if (_entries.Count > _limit)
            {
                _entries.RemoveAt(0);
            }

            _index = _entries.Count - 1;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The current page changed what it shows without a navigation (a row picked): remember it for coming back.</summary>
    public void ReplaceCurrentUrl(string url)
    {
        if (Current is { } current && !Same(url, current.Url))
        {
            _entries[_index] = current with { Url = url };
        }
    }

    /// <summary>The namespace changed on the current page: coming back to it restores this one.</summary>
    public void NamespaceChanged(string? context, string? ns)
    {
        if (Current is { } current && current.Context == context)
        {
            _entries[_index] = current with { Namespace = ns };
        }
    }

    /// <summary>Moves back a step and returns where to go (null: nowhere).</summary>
    public HistoryEntry? Back() => Move(-1);

    public HistoryEntry? Forward() => Move(+1);

    private HistoryEntry? Move(int by)
    {
        var target = _index + by;
        if (target < 0 || target >= _entries.Count)
        {
            return null;
        }

        _index = target;
        _goingTo = _entries[target].Url;
        Changed?.Invoke(this, EventArgs.Empty);
        return _entries[target];
    }

    private static bool Same(string a, string b) => string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.Ordinal);
}
