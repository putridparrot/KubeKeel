using System.Net;
using System.Net.Sockets;

namespace KubePilot.Streaming;

/// <summary>What to forward. <see cref="Resolve"/> picks the pod and pod port for each new connection.</summary>
/// <param name="ContextName">The kubeconfig context.</param>
/// <param name="Namespace">The target's namespace.</param>
/// <param name="Target">What the user chose, e.g. "svc/web" or "pod/web-1".</param>
/// <param name="RemotePort">The port on the target as the user sees it.</param>
/// <param name="LocalPort">The local port to listen on; 0 picks a free one.</param>
public sealed record PortForwardRequest(
    string ContextName,
    string Namespace,
    string Target,
    int RemotePort,
    int LocalPort,
    Func<CancellationToken, Task<(string Pod, int Port)>> Resolve);

public enum PortForwardState
{
    Listening,
    Stopped
}

/// <summary>One running forward, with live counters for the UI.</summary>
public sealed class PortForward
{
    private long _bytesToPod;
    private long _bytesFromPod;
    private int _active;
    private int _total;

    internal PortForward(Guid id, PortForwardRequest request, int localPort)
    {
        Id = id;
        Request = request;
        LocalPort = localPort;
        Started = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; }
    public PortForwardRequest Request { get; }
    public int LocalPort { get; }
    public DateTimeOffset Started { get; }
    public PortForwardState State { get; internal set; } = PortForwardState.Listening;

    /// <summary>The pod the most recent connection went to.</summary>
    public string? LastPod { get; internal set; }

    /// <summary>The most recent connection error (the forward keeps listening after one).</summary>
    public string? LastError { get; internal set; }

    public int ActiveConnections => Volatile.Read(ref _active);
    public int TotalConnections => Volatile.Read(ref _total);
    public long BytesToPod => Interlocked.Read(ref _bytesToPod);
    public long BytesFromPod => Interlocked.Read(ref _bytesFromPod);

    public string Url => $"http://localhost:{LocalPort}";

    internal CancellationTokenSource Stop { get; } = new();
    internal TcpListener? Listener { get; set; }
    internal Task? AcceptLoop { get; set; }

    internal void ConnectionOpened()
    {
        Interlocked.Increment(ref _active);
        Interlocked.Increment(ref _total);
    }

    internal void ConnectionClosed() => Interlocked.Decrement(ref _active);
    internal void AddToPod(long bytes) => Interlocked.Add(ref _bytesToPod, bytes);
    internal void AddFromPod(long bytes) => Interlocked.Add(ref _bytesFromPod, bytes);
}

/// <summary>
/// Runs port-forwards: listens on 127.0.0.1 and, for every accepted connection, opens a tunnel to the pod the
/// request resolves to at that moment. Forwards live until stopped (or the app exits).
/// </summary>
public sealed class PortForwardManager(Func<string, IPodStreams> streamsFor) : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private readonly List<PortForward> _forwards = [];

    public IReadOnlyList<PortForward> Forwards
    {
        get { lock (_lock) { return _forwards.ToList(); } }
    }

    /// <summary>Raised (on a background thread) when forwards start, stop, connect or fail.</summary>
    public event EventHandler? Changed;

    /// <summary>Starts listening. Fails straight away if the local port is in use.</summary>
    /// <exception cref="InvalidOperationException">The local port can't be used.</exception>
    public PortForward Start(PortForwardRequest request)
    {
        var listener = new TcpListener(IPAddress.Loopback, request.LocalPort);
        try
        {
            listener.Start();
        }
        catch (SocketException e)
        {
            throw new InvalidOperationException(e.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? $"Local port {request.LocalPort} is already in use. Pick another, or 0 for any free port."
                : $"Can't listen on local port {request.LocalPort}: {e.Message}", e);
        }

        var forward = new PortForward(Guid.NewGuid(), request, ((IPEndPoint)listener.LocalEndpoint).Port) { Listener = listener };
        forward.AcceptLoop = Task.Run(() => AcceptAsync(forward));

        lock (_lock)
        {
            _forwards.Add(forward);
        }

        RaiseChanged();
        return forward;
    }

    public async Task StopAsync(Guid id)
    {
        PortForward? forward;
        lock (_lock)
        {
            forward = _forwards.FirstOrDefault(f => f.Id == id);
            if (forward is not null)
            {
                _forwards.Remove(forward);
            }
        }

        if (forward is not null)
        {
            await StopForwardAsync(forward);
            RaiseChanged();
        }
    }

    private async Task AcceptAsync(PortForward forward)
    {
        var token = forward.Stop.Token;
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await forward.Listener!.AcceptTcpClientAsync(token);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                forward.LastError = e.Message;
                RaiseChanged();
                continue;
            }

            _ = Task.Run(() => HandleConnectionAsync(forward, client, token));
        }
    }

    private async Task HandleConnectionAsync(PortForward forward, TcpClient client, CancellationToken stop)
    {
        forward.ConnectionOpened();
        RaiseChanged();

        using (client)
        {
            try
            {
                var (pod, port) = await forward.Request.Resolve(stop);
                forward.LastPod = pod;

                var streams = streamsFor(forward.Request.ContextName);
                await using var tunnel = await streams.OpenPortForwardAsync(forward.Request.Namespace, pod, port, stop);
                await using var local = client.GetStream();

                using var connection = CancellationTokenSource.CreateLinkedTokenSource(stop);
                var toPod = PumpAsync(local, tunnel, forward.AddToPod, connection.Token);
                var fromPod = PumpAsync(tunnel, local, forward.AddFromPod, connection.Token);

                // when either side finishes, the connection is over
                await Task.WhenAny(toPod, fromPod);
                await connection.CancelAsync();
                await Task.WhenAll(Quietly(toPod), Quietly(fromPod));
                forward.LastError = null;
            }
            catch (Exception) when (stop.IsCancellationRequested)
            {
                // forward stopped
            }
            catch (Exception e)
            {
                forward.LastError = e.Message;
            }
            finally
            {
                forward.ConnectionClosed();
                RaiseChanged();
            }
        }
    }

    private static async Task PumpAsync(Stream from, Stream to, Action<long> count, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await from.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                return;
            }

            await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            await to.FlushAsync(cancellationToken);
            count(read);
        }
    }

    private static async Task Quietly(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
            // the other direction ended the connection
        }
    }

    private static async Task StopForwardAsync(PortForward forward)
    {
        forward.State = PortForwardState.Stopped;
        await forward.Stop.CancelAsync();
        forward.Listener?.Stop();
        if (forward.AcceptLoop is not null)
        {
            await Quietly(forward.AcceptLoop);
        }
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    public async ValueTask DisposeAsync()
    {
        List<PortForward> forwards;
        lock (_lock)
        {
            forwards = _forwards.ToList();
            _forwards.Clear();
        }

        foreach (var forward in forwards)
        {
            await StopForwardAsync(forward);
        }
    }
}
