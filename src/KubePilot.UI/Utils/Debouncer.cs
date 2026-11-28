namespace KubePilot.Utils;

/// <summary>
/// Runs an action once input pauses: each <see cref="Run"/> cancels the one before it, so only the last call within
/// <see cref="Delay"/> fires. Used by filter boxes so a whole list isn't filtered and re-rendered on every keystroke.
/// The action runs on the thread pool: components wrap it in <c>InvokeAsync</c>.
/// </summary>
public sealed class Debouncer(TimeSpan delay) : IDisposable
{
    /// <summary>The default pause for filter boxes: long enough to skip keystrokes, short enough to feel live.</summary>
    public static readonly TimeSpan Typing = TimeSpan.FromMilliseconds(250);

    private CancellationTokenSource? _pending;

    public Debouncer() : this(Typing)
    {
    }

    public TimeSpan Delay { get; } = delay;

    public void Run(Func<Task> action)
    {
        Cancel();
        var pending = _pending = new CancellationTokenSource();
        _ = Task.Delay(Delay, pending.Token).ContinueWith(_ => action(), pending.Token,
            TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    public void Cancel()
    {
        _pending?.Cancel();
        _pending = null;
    }

    public void Dispose() => Cancel();
}
