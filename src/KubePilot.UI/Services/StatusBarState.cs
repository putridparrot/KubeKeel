namespace KubePilot.Services;

public enum PageStatusKind
{
    Neutral,
    Live,
    Warning,

    /// <summary>Still loading (the status bar says so; the page shows its own progress bar).</summary>
    Loading
}

/// <summary>What the current page reports about itself, e.g. "Live · 42 pods".</summary>
public sealed record PageStatus(string Text, PageStatusKind Kind = PageStatusKind.Neutral, string? Tooltip = null);

/// <summary>A short-lived note about something that just happened, e.g. "Scaled deploy/web to 3".</summary>
public sealed record StatusMessage(string Text, bool Success, DateTimeOffset At);

/// <summary>
/// What the status bar shows besides cluster health: the current page's own status, and recent action results.
/// Pages report with <see cref="SetPage"/> (and clear it when they go); actions call <see cref="Post"/>.
/// </summary>
public sealed class StatusBarState
{
    /// <summary>How long a message stays up.</summary>
    public static readonly TimeSpan MessageLifetime = TimeSpan.FromSeconds(8);

    private readonly Lock _lock = new();
    private object? _pageOwner;

    public PageStatus? Page { get; private set; }
    public StatusMessage? Message { get; private set; }

    public event EventHandler? Changed;

    /// <summary>Sets the page status; null clears it. Only the page that set it can clear it (pages overlap briefly while navigating).</summary>
    public void SetPage(object owner, PageStatus? status)
    {
        lock (_lock)
        {
            if (status is null && !ReferenceEquals(owner, _pageOwner))
            {
                return;
            }

            if (ReferenceEquals(owner, _pageOwner) && status == Page)
            {
                return;
            }

            _pageOwner = status is null ? null : owner;
            Page = status;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Post(string text, bool success = true)
    {
        var message = new StatusMessage(text, success, DateTimeOffset.UtcNow);
        lock (_lock)
        {
            Message = message;
        }

        Changed?.Invoke(this, EventArgs.Empty);

        _ = Task.Delay(MessageLifetime).ContinueWith(_ =>
        {
            lock (_lock)
            {
                if (Message != message)
                {
                    return; // a newer message replaced it
                }

                Message = null;
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }, TaskScheduler.Default);
    }
}
