using System.Diagnostics;
using System.Text.Json;
using KubePilot.Api;

namespace KubePilot.Clusters;

public enum ClusterHealthState
{
    /// <summary>No context, or not checked yet.</summary>
    Unknown,
    Connected,
    Unreachable
}

/// <param name="Version">The server's Kubernetes version (gitVersion, e.g. "v1.31.2"); kept from the last success.</param>
/// <param name="Latency">How long the last check took.</param>
public sealed record ClusterHealth(
    string? Context,
    ClusterHealthState State,
    string? Version = null,
    TimeSpan? Latency = null,
    DateTimeOffset? CheckedAt = null,
    string? Error = null)
{
    public static readonly ClusterHealth None = new(null, ClusterHealthState.Unknown);
}

/// <summary>
/// Checks that the active context's API server answers, by GETting /version (cheap, and allowed for any
/// authenticated user): every 30s while it's fine, every 10s after a failure so recovery shows quickly.
/// </summary>
public sealed class ClusterHealthMonitor : IAsyncDisposable
{
    public static readonly TimeSpan HealthyInterval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly Func<string, IKubeApi> _apiFor;
    private readonly Lock _lock = new();
    private CancellationTokenSource? _loop;

    public ClusterHealthMonitor(Func<string, IKubeApi> apiFor) => _apiFor = apiFor;

    public ClusterHealth Current { get; private set; } = ClusterHealth.None;

    /// <summary>Raised (on a background thread) after each check, and when the watched context changes.</summary>
    public event EventHandler? Changed;

    /// <summary>Starts checking <paramref name="context"/> (stopping any previous one); null stops checking.</summary>
    public void Watch(string? context)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource? loop = null;
        lock (_lock)
        {
            if (context == Current.Context && _loop is not null)
            {
                return;
            }

            previous = _loop;
            _loop = context is null ? null : loop = new CancellationTokenSource();
            Current = context is null ? ClusterHealth.None : new ClusterHealth(context, ClusterHealthState.Unknown);
        }

        previous?.Cancel();
        Changed?.Invoke(this, EventArgs.Empty);
        if (loop is not null)
        {
            _ = Task.Run(() => LoopAsync(context!, loop.Token));
        }
    }

    private async Task LoopAsync(string context, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                IKubeApi api;
                try
                {
                    api = _apiFor(context);
                }
                catch (Exception e)
                {
                    Publish(context, new ClusterHealth(context, ClusterHealthState.Unreachable, Current.Version, null, DateTimeOffset.UtcNow, e.Message), cancellationToken);
                    await Task.Delay(RetryInterval, cancellationToken);
                    continue;
                }

                var health = await CheckAsync(api, context, Current.Version, cancellationToken);
                Publish(context, health, cancellationToken);
                await Task.Delay(health.State == ClusterHealthState.Connected ? HealthyInterval : RetryInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped, or moved to another context
        }
    }

    private void Publish(string context, ClusterHealth health, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (cancellationToken.IsCancellationRequested || Current.Context != context)
            {
                return; // a late answer for a context we've left
            }

            Current = health;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>One check: GET /version, timed.</summary>
    /// <param name="lastVersion">Kept in the result when the check fails, so the UI can still show it.</param>
    public static async Task<ClusterHealth> CheckAsync(IKubeApi api, string context, string? lastVersion = null,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        var watch = Stopwatch.StartNew();
        try
        {
            var version = await api.GetAsync("/version", timeout.Token);
            var gitVersion = version.ValueKind == JsonValueKind.Object && version.TryGetProperty("gitVersion", out var v) ? v.GetString() : null;
            return new ClusterHealth(context, ClusterHealthState.Connected, gitVersion ?? lastVersion, watch.Elapsed, DateTimeOffset.UtcNow);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            var error = e is OperationCanceledException ? $"No answer within {Timeout.TotalSeconds:0}s" : e.Message;
            return new ClusterHealth(context, ClusterHealthState.Unreachable, lastVersion, watch.Elapsed, DateTimeOffset.UtcNow, error);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_lock)
        {
            _loop?.Cancel();
            _loop = null;
        }

        return ValueTask.CompletedTask;
    }
}
