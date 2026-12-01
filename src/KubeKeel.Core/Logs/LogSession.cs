using KubeKeel.Api;

namespace KubeKeel.Logs;

/// <summary>
/// Streams logs from any number of containers into one buffer ordered by timestamp (so several pods
/// read as one timeline), capped at <see cref="Capacity"/> lines.
/// <para>
/// When following, a stream that ends (the container restarted or stopped, or the connection dropped)
/// is reopened from the last line's timestamp; lines already seen are skipped, so a restart neither
/// loses nor repeats output.
/// </para>
/// </summary>
public sealed class LogSession : IAsyncDisposable
{
    private readonly Func<string?, IKubeApi> _api;
    private readonly Func<int, TimeSpan> _backoff;
    private readonly TimeSpan _reconnectDelay;
    private readonly Lock _lock = new();
    private readonly List<LogLine> _lines = [];
    private readonly Dictionary<LogTarget, Stream> _streams = new();
    private LogOptions _options = new();
    private long _sequence;
    private long _version;

    /// <param name="api">Resolves the API on each (re)connect.</param>
    /// <param name="capacity">Maximum lines kept; the oldest are dropped first.</param>
    /// <param name="backoff">Delay before retry N after consecutive failures (default 1s doubling to 30s).</param>
    /// <param name="reconnectDelay">Delay before reopening a followed stream that ended normally (default 2s).</param>
    public LogSession(Func<IKubeApi> api, int capacity = 50_000, Func<int, TimeSpan>? backoff = null, TimeSpan? reconnectDelay = null)
        : this(_ => api(), capacity, backoff, reconnectDelay)
    {
    }

    /// <param name="api">
    /// Resolves the API for a target's <see cref="LogTarget.Context"/> on each (re)connect (null: the default one), so
    /// one session can stream from several clusters into one timeline.
    /// </param>
    /// <param name="capacity">Maximum lines kept; the oldest are dropped first.</param>
    /// <param name="backoff">Delay before retry N after consecutive failures (default 1s doubling to 30s).</param>
    /// <param name="reconnectDelay">Delay before reopening a followed stream that ended normally (default 2s).</param>
    public LogSession(Func<string?, IKubeApi> api, int capacity = 50_000, Func<int, TimeSpan>? backoff = null, TimeSpan? reconnectDelay = null)
    {
        _api = api;
        Capacity = capacity;
        _backoff = backoff ?? (n => TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(n - 1, 5)))));
        _reconnectDelay = reconnectDelay ?? TimeSpan.FromSeconds(2);
    }

    public int Capacity { get; }

    /// <summary>True once lines have been dropped to stay within <see cref="Capacity"/>.</summary>
    public bool Truncated { get; private set; }

    /// <summary>Increments whenever lines or stream statuses change.</summary>
    public long Version => Interlocked.Read(ref _version);

    public IReadOnlyList<LogLine> Snapshot()
    {
        lock (_lock)
        {
            return _lines.ToList();
        }
    }

    public IReadOnlyDictionary<LogTarget, LogStreamStatus> Statuses
    {
        get
        {
            lock (_lock)
            {
                return _streams.ToDictionary(s => s.Key, s => s.Value.Status);
            }
        }
    }

    /// <summary>
    /// Streams exactly these targets: new ones are opened, ones no longer listed are closed (their lines are
    /// kept). Changing <paramref name="options"/> clears the buffer and reopens every stream.
    /// </summary>
    public void SetTargets(IEnumerable<LogTarget> targets, LogOptions options)
    {
        var wanted = targets.ToHashSet();
        List<Stream> stopped;

        lock (_lock)
        {
            var optionsChanged = options != _options;
            _options = options;

            stopped = _streams.Where(s => optionsChanged || !wanted.Contains(s.Key)).Select(s => s.Value).ToList();
            foreach (var stream in stopped)
            {
                _streams.Remove(stream.Target);
            }

            if (optionsChanged)
            {
                _lines.Clear();
                Truncated = false;
            }

            foreach (var target in wanted.Where(t => !_streams.ContainsKey(t)))
            {
                var stream = new Stream(target, options);
                _streams[target] = stream;
                stream.Task = Task.Run(() => RunAsync(stream));
            }
        }

        foreach (var stream in stopped)
        {
            stream.Cancellation.Cancel();
        }

        Bump();
    }

    public void Clear()
    {
        lock (_lock)
        {
            _lines.Clear();
            Truncated = false;
        }

        Bump();
    }

    private async Task RunAsync(Stream stream)
    {
        var token = stream.Cancellation.Token;
        DateTimeOffset? last = null;
        var seenAtLast = new HashSet<string>(StringComparer.Ordinal);
        var failures = 0;
        LogLine? entry = null; // the line the next continuation (stack frame...) would belong to

        while (!token.IsCancellationRequested)
        {
            SetStatus(stream, new LogStreamStatus(last is null ? LogStreamState.Connecting : LogStreamState.Retrying, stream.Status.Message));
            try
            {
                var received = false;
                await foreach (var raw in _api(stream.Target.Context).StreamLinesAsync(BuildPath(stream.Target, stream.Options, last), token))
                {
                    if (!received)
                    {
                        received = true;
                        failures = 0;
                        SetStatus(stream, new LogStreamStatus(LogStreamState.Streaming));
                    }

                    var (timestamp, timestampText, text) = LogLineParser.Parse(raw);

                    // after a reconnect from sinceTime the server repeats the last second; skip what we have
                    if (timestamp is { } ts && last is { } previous)
                    {
                        if (ts < previous || (ts == previous && seenAtLast.Contains(text)))
                        {
                            continue;
                        }
                    }

                    if (timestamp is { } current)
                    {
                        if (current != last)
                        {
                            last = current;
                            seenAtLast.Clear();
                        }

                        seenAtLast.Add(text);
                    }

                    var line = new LogLine(Interlocked.Increment(ref _sequence), timestamp, timestampText, text, stream.Target);

                    // a stack frame, "Caused by:", an indented message line...: part of the entry before it, so it
                    // takes that entry's level and filters with it
                    if (entry is not null && LogContinuation.IsContinuation(text)
                        && (timestamp is null || entry.Timestamp is null || timestamp.Value - entry.Timestamp.Value <= LogContinuation.MaxGap))
                    {
                        line = line with { Entry = entry.Entry, Level = entry.Level };
                    }
                    else
                    {
                        entry = line;
                    }

                    Append(line);
                }

                if (!stream.Options.Follow || stream.Options.Previous)
                {
                    SetStatus(stream, new LogStreamStatus(LogStreamState.Ended));
                    return;
                }

                if (!received)
                {
                    SetStatus(stream, new LogStreamStatus(LogStreamState.Streaming)); // connected, just nothing new
                }

                // following and the stream ended: the container stopped or restarted, or the connection was closed
                SetStatus(stream, new LogStreamStatus(LogStreamState.Retrying, "Log stream ended; reconnecting"));
                await Task.Delay(_reconnectDelay, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                if (stream.Options.Previous && e is KubeApiException)
                {
                    SetStatus(stream, new LogStreamStatus(LogStreamState.Ended, e.Message)); // e.g. no previous instance
                    return;
                }

                failures++;
                SetStatus(stream, new LogStreamStatus(LogStreamState.Retrying, e.Message));

                try
                {
                    await Task.Delay(_backoff(failures), token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    public static string BuildPath(LogTarget target, LogOptions options, DateTimeOffset? since = null)
    {
        var query = new List<string> { "timestamps=true", $"container={Uri.EscapeDataString(target.Container)}" };

        if (options.Previous)
        {
            query.Add("previous=true");
        }
        else if (options.Follow)
        {
            query.Add("follow=true");
        }

        // a reconnect resumes from the last line seen (sinceTime has one-second precision; the duplicate lines from
        // that second are skipped by the reader); a first open uses the chosen time range or line count
        query.Add(since is { } s
            ? $"sinceTime={Uri.EscapeDataString(s.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture))}"
            : options.SinceSeconds is > 0 and var seconds
                ? $"sinceSeconds={seconds}"
                : $"tailLines={options.TailLines}");

        return $"/api/v1/namespaces/{Uri.EscapeDataString(target.Namespace)}/pods/{Uri.EscapeDataString(target.Pod)}/log?{string.Join("&", query)}";
    }

    private void Append(LogLine line)
    {
        lock (_lock)
        {
            // keep the buffer in timestamp order; nearly always this is an append at the end
            var index = _lines.Count;
            if (line.Timestamp is { } ts)
            {
                while (index > 0 && _lines[index - 1].Timestamp is { } before && before > ts)
                {
                    index--;
                }
            }

            _lines.Insert(index, line);

            if (_lines.Count > Capacity)
            {
                _lines.RemoveRange(0, _lines.Count - Capacity);
                Truncated = true;
            }
        }

        Bump();
    }

    private void SetStatus(Stream stream, LogStreamStatus status)
    {
        if (stream.Status == status)
        {
            return;
        }

        stream.Status = status;
        Bump();
    }

    private void Bump() => Interlocked.Increment(ref _version);

    public async ValueTask DisposeAsync()
    {
        List<Stream> streams;
        lock (_lock)
        {
            streams = _streams.Values.ToList();
            _streams.Clear();
        }

        foreach (var stream in streams)
        {
            await stream.Cancellation.CancelAsync();
        }

        foreach (var stream in streams)
        {
            try
            {
                if (stream.Task is not null)
                {
                    await stream.Task;
                }
            }
            catch (OperationCanceledException)
            {
                // stopping
            }

            stream.Cancellation.Dispose();
        }
    }

    private sealed class Stream(LogTarget target, LogOptions options)
    {
        public LogTarget Target { get; } = target;
        public LogOptions Options { get; } = options;
        public CancellationTokenSource Cancellation { get; } = new();
        public LogStreamStatus Status { get; set; } = new(LogStreamState.Connecting);
        public Task? Task { get; set; }
    }
}
