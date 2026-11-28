using System.Text;
using k8s;

namespace KubePilot.Streaming;

/// <summary>
/// <see cref="IPodStreams"/> over the Kubernetes WebSocket protocols (v4.channel.k8s.io), using the client's
/// connection settings and credentials.
/// </summary>
public sealed class KubernetesPodStreams(Kubernetes client) : IPodStreams
{
    private const string Protocol = "v4.channel.k8s.io";

    public async Task<Stream> OpenPortForwardAsync(string ns, string pod, int port, CancellationToken cancellationToken = default)
    {
        var socket = await client.WebSocketNamespacedPodPortForwardAsync(pod, ns, [port], Protocol, cancellationToken: cancellationToken);
        var demux = new StreamDemuxer(socket, StreamType.PortForward);
        demux.Start();

        // for the first (only) port: channel 0 carries data, channel 1 errors; the demuxer strips the port prefix
        var data = demux.GetStream((byte?)0, (byte?)0);
        return new OwningStream(data, () =>
        {
            demux.Dispose();
            socket.Dispose();
        });
    }

    public async Task<ExecChannels> OpenExecAsync(string ns, string pod, string? container, IReadOnlyList<string> command, bool tty,
        CancellationToken cancellationToken = default)
    {
        var socket = await client.WebSocketNamespacedPodExecAsync(pod, ns, command, container,
            stderr: true, stdin: true, stdout: true, tty: tty, webSocketSubProtocol: Protocol, cancellationToken: cancellationToken);
        var demux = new StreamDemuxer(socket, StreamType.RemoteCommand);
        demux.Start();

        // wrapped for real async I/O (see OwningStream); the channels, not these streams, own the connection
        var output = new OwningStream(demux.GetStream(ChannelIndex.StdOut, null), () => { });
        var input = new OwningStream(demux.GetStream(null, ChannelIndex.StdIn), () => { });
        var resize = demux.GetStream(null, ChannelIndex.Resize);
        var errors = demux.GetStream(ChannelIndex.Error, null);

        // the error channel carries a single Status document when the process ends
        var status = Task.Run(async () =>
        {
            using var reader = new StreamReader(errors, Encoding.UTF8);
            return ExecStatus.Parse(await reader.ReadToEndAsync());
        });

        async Task Resize(int columns, int rows)
        {
            var json = Encoding.UTF8.GetBytes($$"""{"Width":{{columns}},"Height":{{rows}}}""");
            await resize.WriteAsync(json);
            await resize.FlushAsync();
        }

        return new ExecChannels(output, input, Resize, status, () =>
        {
            demux.Dispose();
            socket.Dispose();
        });
    }

    /// <summary>
    /// Wraps one of the demuxer's streams: real async reads and writes, and disposing it closes the connection.
    /// </summary>
    /// <remarks>
    /// The client's MuxedStream implements only synchronous Read/Write. Stream's default async versions go through
    /// one semaphore shared by reads and writes, so on a duplex tunnel a pending read (waiting for the pod) blocks
    /// every write (the next request): HTTP keep-alive hangs on its second request. They also ignore cancellation
    /// once started. So run the synchronous calls on the thread pool, and stop waiting for a read when cancelled
    /// (the abandoned read ends when the connection is disposed).
    /// </remarks>
    private sealed class OwningStream(Stream inner, Action onDispose) : Stream
    {
        private int _disposed;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await Task.Run(() => inner.Read(buffer.Span), CancellationToken.None).WaitAsync(cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Run(() => inner.Write(buffer.Span), CancellationToken.None);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.Run(inner.Flush, CancellationToken.None);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                inner.Dispose();
                onDispose();
            }

            base.Dispose(disposing);
        }
    }
}

public static class PodStreamsExtensions
{
    /// <summary>The streaming protocols over a connection's client (and its credentials).</summary>
    public static IPodStreams PodStreams(this Clusters.IClusterConnection connection) =>
        connection.Client is Kubernetes client
            ? new KubernetesPodStreams(client)
            : throw new NotSupportedException("Streaming needs the Kubernetes client.");
}
