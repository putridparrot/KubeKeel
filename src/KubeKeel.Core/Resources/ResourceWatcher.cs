using System.Net;
using System.Text.Json;
using KubeKeel.Api;

namespace KubeKeel.Resources;

public enum WatcherStatus
{
    /// <summary>Doing the initial list.</summary>
    Starting,

    /// <summary>Listed and watching; <see cref="ResourceWatcher.Snapshot"/> reflects the cluster.</summary>
    Synced,

    /// <summary>Lost the connection or hit an error; retrying with backoff. The last known items are kept.</summary>
    Reconnecting,

    Stopped,

    /// <summary>
    /// The API refused (403 Forbidden or 401 Unauthorized): not retried, since it would only be refused again.
    /// <see cref="ResourceWatcher.Resync"/> (a user's refresh) tries once more.
    /// </summary>
    Denied,

    /// <summary>
    /// The optional API behind the type isn't answering (metrics-server not running or not ready: 503/404). Checked
    /// again only every few minutes, since that rarely changes quickly; <see cref="ResourceWatcher.Resync"/> checks now.
    /// </summary>
    Unavailable
}

/// <summary>
/// Keeps an in-memory copy of one resource collection up to date, informer-style: list, then watch from
/// the list's resourceVersion, applying ADDED/MODIFIED/DELETED. When the server closes the stream it
/// re-watches from the last seen version; when that version has expired (410 Gone) it re-lists.
/// </summary>
public sealed class ResourceWatcher : IAsyncDisposable
{
    private const int PageSize = 500;

    private readonly Func<IKubeApi> _api;
    private readonly Func<int, TimeSpan> _backoff;
    private readonly int _watchTimeoutSeconds;
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private Dictionary<string, KubeObject> _items = new(StringComparer.Ordinal);
    private CancellationTokenSource? _iteration;
    private Task? _loop;
    private long _version;

    /// <param name="api">Resolves the API to use; called on every (re)connect so a replaced connection is picked up.</param>
    /// <param name="type">The resource type to watch; must support list and watch.</param>
    /// <param name="ns">The namespace to watch, or null/empty for all namespaces (or a cluster-scoped type).</param>
    /// <param name="backoff">Delay before retry N (1-based) after consecutive failures; defaults to 1s doubling to 30s.</param>
    /// <param name="watchTimeoutSeconds">How long the server holds each watch open before we re-watch.</param>
    /// <param name="pollInterval">For types that can be listed but not watched (e.g. metrics), how often to re-list.</param>
    /// <param name="unavailableRetry">How long to wait before checking an unavailable metrics API again (default 5 minutes).</param>
    public ResourceWatcher(Func<IKubeApi> api, ResourceType type, string? ns = null,
        Func<int, TimeSpan>? backoff = null, int watchTimeoutSeconds = 290, TimeSpan? pollInterval = null,
        TimeSpan? unavailableRetry = null)
    {
        _api = api;
        Type = type;
        Namespace = type.Namespaced && !string.IsNullOrEmpty(ns) ? ns : null;
        _backoff = backoff ?? DefaultBackoff;
        _watchTimeoutSeconds = watchTimeoutSeconds;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(10);
        _unavailableRetry = unavailableRetry ?? TimeSpan.FromMinutes(5);
    }

    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _unavailableRetry;

    /// <summary>How often a watch refused for sign-in (401) tries again: soon after the user has signed in again.</summary>
    public TimeSpan SignInRetry { get; init; } = TimeSpan.FromSeconds(30);

    // Metrics come from an add-on (metrics-server) behind the API server: when it isn't running or isn't ready, its
    // types answer 503 (or 404), and that's not a dropped connection to hurry back from. Only metrics: a 503 from a
    // core type is more likely a momentary overload, which the normal backoff handles.
    private bool IsUnavailable(KubeApiException e) =>
        Type.Group == Metrics.ResourceMetrics.Group && e.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.NotFound;

    /// <summary>True when the type can't be watched, so the collection is re-listed periodically instead.</summary>
    public bool IsPolling => !Type.CanWatch;

    public ResourceType Type { get; }
    public string? Namespace { get; }

    public WatcherStatus Status { get; private set; } = WatcherStatus.Starting;

    /// <summary>The most recent error, while <see cref="Status"/> is <see cref="WatcherStatus.Reconnecting"/>, <see cref="WatcherStatus.Denied"/> or <see cref="WatcherStatus.Unavailable"/>.</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// <see cref="WatcherStatus.Denied"/> because the cluster couldn't be signed in to (401: an expired cloud login, a
    /// sign-in profile not signed in yet), rather than not allowed (403). Signing in fixes it, and it's retried.
    /// </summary>
    public bool NotSignedIn { get; private set; }

    /// <summary>The resourceVersion the next watch will start from.</summary>
    public string? ResourceVersion { get; private set; }

    /// <summary>Increments whenever the items or status change; cheap for a UI to poll for "anything new?".</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>How many times the collection has been (re)listed; useful for diagnostics and tests.</summary>
    public int ListCount { get; private set; }

    /// <summary>Raised (on a background thread) after the items or status change.</summary>
    public event EventHandler? Changed;

    public IReadOnlyList<KubeObject> Snapshot()
    {
        lock (_lock)
        {
            return _items.Values.ToList();
        }
    }

    public bool TryGet(string key, out KubeObject? item)
    {
        lock (_lock)
        {
            return _items.TryGetValue(key, out item);
        }
    }

    public void Start()
    {
        lock (_lock)
        {
            _loop ??= Task.Run(() => RunAsync(_stop.Token));
        }
    }

    /// <summary>Forces a fresh list (e.g. a user-initiated refresh).</summary>
    public void Resync()
    {
        lock (_lock)
        {
            _forceList = true;
            _iteration?.Cancel();
        }
    }

    private volatile bool _forceList;

    private async Task RunAsync(CancellationToken stop)
    {
        var needList = true;
        var failures = 0;

        while (!stop.IsCancellationRequested)
        {
            CancellationTokenSource iteration;
            lock (_lock)
            {
                iteration = _iteration = CancellationTokenSource.CreateLinkedTokenSource(stop);
            }

            try
            {
                var api = _api();

                if (needList || _forceList)
                {
                    _forceList = false;
                    await ListAsync(api, iteration.Token);
                    needList = false;
                    failures = 0;
                    SetStatus(WatcherStatus.Synced, null);
                }

                if (IsPolling)
                {
                    await Task.Delay(_pollInterval, iteration.Token);
                    needList = true;
                    continue;
                }

                await foreach (var change in api.WatchAsync(WatchPath(), iteration.Token))
                {
                    if (!Apply(change))
                    {
                        needList = true; // the version we were watching from has expired
                        break;
                    }

                    failures = 0;
                }

                // otherwise the server ended the watch (timeoutSeconds): re-watch from ResourceVersion
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Resync() cancelled this iteration; _forceList makes the next one re-list
            }
            catch (KubeApiException e) when (e.IsGone)
            {
                needList = true;
            }
            catch (KubeApiException e) when (e.IsDenied)
            {
                // 403, no permission: asking again won't change that, so wait for an explicit Resync (or stop) instead
                // of retrying in a loop. 401, not signed in (an expired cloud login, a credential plugin failing): that
                // changes when the user signs in again (az login...), so try again now and then
                needList = true;
                SetStatus(WatcherStatus.Denied, e.Message, notSignedIn: e.StatusCode == System.Net.HttpStatusCode.Unauthorized);
                try
                {
                    await Task.Delay(e.StatusCode == System.Net.HttpStatusCode.Unauthorized ? SignInRetry : Timeout.InfiniteTimeSpan, iteration.Token);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    // Resync(): try again
                }
            }
            catch (KubeApiException e) when (IsUnavailable(e))
            {
                needList = true;
                SetStatus(WatcherStatus.Unavailable, e.Message);
                try
                {
                    await Task.Delay(_unavailableRetry, iteration.Token);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    // Resync(): check now
                }
            }
            catch (Exception e)
            {
                failures++;
                needList = true;
                SetStatus(WatcherStatus.Reconnecting, e.Message);

                try
                {
                    await Task.Delay(_backoff(failures), stop);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                lock (_lock)
                {
                    _iteration = null;
                }

                iteration.Dispose();
            }
        }

        SetStatus(WatcherStatus.Stopped, null);
    }

    private async Task ListAsync(IKubeApi api, CancellationToken cancellationToken)
    {
        var items = new Dictionary<string, KubeObject>(StringComparer.Ordinal);
        string? continueToken = null;
        string? resourceVersion = null;

        do
        {
            var query = $"?limit={PageSize}" + (continueToken is null ? "" : $"&continue={Uri.EscapeDataString(continueToken)}");
            var page = await api.GetAsync(Type.ListPath(Namespace) + query, cancellationToken);

            if (page.TryGetProperty("items", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var element in array.EnumerateArray())
                {
                    var item = new KubeObject(element, Type.Kind, Type.GroupVersion);
                    items[item.Key] = item;
                }
            }

            var metadata = page.TryGetProperty("metadata", out var m) ? m : default;
            resourceVersion = GetString(metadata, "resourceVersion") ?? resourceVersion;
            continueToken = GetString(metadata, "continue");
        }
        while (!string.IsNullOrEmpty(continueToken));

        lock (_lock)
        {
            _items = items;
            ResourceVersion = resourceVersion;
            ListCount++;
        }

        RaiseChanged();
    }

    /// <returns>false when the watch must be abandoned and the collection re-listed.</returns>
    private bool Apply(WatchEvent change)
    {
        switch (change.Type)
        {
            case WatchEvent.Added:
            case WatchEvent.Modified:
            {
                var item = new KubeObject(change.Object, Type.Kind, Type.GroupVersion);
                lock (_lock)
                {
                    _items[item.Key] = item;
                    ResourceVersion = item.ResourceVersion ?? ResourceVersion;
                }

                RaiseChanged();
                return true;
            }

            case WatchEvent.Deleted:
            {
                var item = new KubeObject(change.Object, Type.Kind, Type.GroupVersion);
                lock (_lock)
                {
                    _items.Remove(item.Key);
                    ResourceVersion = item.ResourceVersion ?? ResourceVersion;
                }

                RaiseChanged();
                return true;
            }

            case WatchEvent.Bookmark:
            {
                // a bookmark only advances the version we can resume from
                var metadata = change.Object.TryGetProperty("metadata", out var m) ? m : default;
                lock (_lock)
                {
                    ResourceVersion = GetString(metadata, "resourceVersion") ?? ResourceVersion;
                }

                return true;
            }

            case WatchEvent.Error:
            {
                var error = KubeApiException.FromStatus(change.Object);
                if (error.IsGone)
                {
                    return false;
                }

                throw error;
            }

            default:
                return true;
        }
    }

    private string WatchPath()
    {
        var query = $"?watch=true&allowWatchBookmarks=true&timeoutSeconds={_watchTimeoutSeconds}";
        if (!string.IsNullOrEmpty(ResourceVersion))
        {
            query += $"&resourceVersion={Uri.EscapeDataString(ResourceVersion)}";
        }

        return Type.ListPath(Namespace) + query;
    }

    private void SetStatus(WatcherStatus status, string? error, bool notSignedIn = false)
    {
        if (Status == status && LastError == error && NotSignedIn == notSignedIn)
        {
            return;
        }

        Status = status;
        LastError = error;
        NotSignedIn = notSignedIn;
        RaiseChanged();
    }

    private void RaiseChanged()
    {
        Interlocked.Increment(ref _version);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static string? GetString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static TimeSpan DefaultBackoff(int failures) =>
        TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(failures - 1, 5))));

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        Task? loop;
        lock (_lock)
        {
            loop = _loop;
        }

        if (loop is not null)
        {
            try
            {
                await loop;
            }
            catch (OperationCanceledException)
            {
                // stopping
            }
        }

        _stop.Dispose();
    }
}
