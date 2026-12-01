using KubeKeel.Settings;
using Microsoft.JSInterop;

namespace KubeKeel.Services;

/// <summary>
/// How long revealed secret values stay shown, and copying them: Settings' Privacy section. Revealed values are hidden
/// again after a time (<see cref="HideAfter"/>), and all at once when the window loses focus (screen sharing, switching
/// app: <see cref="HideAll"/>); a copied value is cleared from the clipboard after the same time.
/// </summary>
public sealed class SecretVisibility(ISettingsService settings, IJSRuntime js)
{
    /// <summary>Raised when every revealed value should be hidden (the window lost focus).</summary>
    public event EventHandler? HideAll;

    /// <summary>How long a revealed value stays shown; null for until it's hidden by hand.</summary>
    public TimeSpan? HideAfter => settings.Current.SecretHideAfter;

    /// <summary>The window lost focus (from kubekeel.js, through MainLayout).</summary>
    public void WindowLostFocus()
    {
        if (settings.Current.HideSecretsOnBlur)
        {
            HideAll?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Copies a secret value, to be cleared from the clipboard later (if that's on). Returns when it'll go, if it will.</summary>
    public async Task<TimeSpan?> CopyAsync(string value)
    {
        var clearAfter = settings.Current.ClearCopiedSecrets ? HideAfter : null;
        await js.InvokeVoidAsync("KubeKeel.secretClipboard.copy", value, clearAfter is { } t ? (int)t.TotalMilliseconds : 0);
        return clearAfter;
    }

    /// <summary>"cleared from the clipboard in 1 min" for a status message, or empty when it won't be.</summary>
    public static string ClearedNote(TimeSpan? after) => after is { } t ? $" (cleared from the clipboard in {Describe(t)})" : "";

    public static string Describe(TimeSpan time) => time.TotalSeconds < 60 ? $"{time.TotalSeconds:0} s" : $"{time.TotalMinutes:0.#} min";
}

/// <summary>
/// Things shown on request (a Secret's values, by key), each hidden again <c>hideAfter</c> after it was revealed. Ticks
/// once a second while anything's shown, so a countdown can be drawn; <c>changed</c> is called from that timer.
/// </summary>
public sealed class RevealSet<TKey> : IDisposable where TKey : notnull
{
    private readonly Func<TimeSpan?> _hideAfter;
    private readonly Action _changed;
    private readonly Dictionary<TKey, DateTimeOffset> _shown = [];
    private readonly Lock _lock = new();
    private CancellationTokenSource? _ticking;

    public RevealSet(Func<TimeSpan?> hideAfter, Action changed)
    {
        _hideAfter = hideAfter;
        _changed = changed;
    }

    public bool IsRevealed(TKey key)
    {
        lock (_lock)
        {
            return _shown.ContainsKey(key);
        }
    }

    public bool Any
    {
        get
        {
            lock (_lock)
            {
                return _shown.Count > 0;
            }
        }
    }

    /// <summary>Whole seconds until it's hidden again; null when it isn't shown, or stays shown.</summary>
    public int? SecondsLeft(TKey key)
    {
        lock (_lock)
        {
            return _shown.TryGetValue(key, out var at) && _hideAfter() is { } after
                ? Math.Max(1, (int)Math.Ceiling((at + after - DateTimeOffset.UtcNow).TotalSeconds))
                : null;
        }
    }

    /// <summary>Shows it (again: revealing it again restarts its time).</summary>
    public void Reveal(TKey key)
    {
        lock (_lock)
        {
            _shown[key] = DateTimeOffset.UtcNow;
        }

        EnsureTicking();
    }

    public void Hide(TKey key)
    {
        lock (_lock)
        {
            _shown.Remove(key);
        }
    }

    public void Toggle(TKey key)
    {
        if (IsRevealed(key))
        {
            Hide(key);
        }
        else
        {
            Reveal(key);
        }
    }

    public void HideAll()
    {
        lock (_lock)
        {
            _shown.Clear();
        }
    }

    private void EnsureTicking()
    {
        lock (_lock)
        {
            if (_ticking is not null || _hideAfter() is null)
            {
                return;
            }

            _ticking = new CancellationTokenSource();
            _ = TickAsync(_ticking.Token);
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                bool any;
                lock (_lock)
                {
                    if (_hideAfter() is { } after)
                    {
                        var now = DateTimeOffset.UtcNow;
                        foreach (var key in _shown.Where(s => now - s.Value >= after).Select(s => s.Key).ToList())
                        {
                            _shown.Remove(key);
                        }
                    }

                    any = _shown.Count > 0;
                    if (!any)
                    {
                        _ticking = null; // started again by the next Reveal
                    }
                }

                _changed(); // the countdown, or the value hidden
                if (!any)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // disposed
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _ticking?.Cancel();
            _ticking = null;
            _shown.Clear();
        }
    }
}
