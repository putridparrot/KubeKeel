using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text;
using KubePilot.Resources;
using KubePilot.Streaming;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

/// <summary>A connected pair of in-memory streams: what one writes, the other reads.</summary>
internal static class DuplexPipe
{
    public static (Stream A, Stream B) Create()
    {
        var aToB = new Pipe();
        var bToA = new Pipe();
        return (new Duplex(bToA.Reader.AsStream(), aToB.Writer.AsStream()), new Duplex(aToB.Reader.AsStream(), bToA.Writer.AsStream()));
    }

    private sealed class Duplex(Stream read, Stream write) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => read.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => read.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => write.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => write.WriteAsync(buffer, cancellationToken);
        public override void Flush() => write.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => write.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                write.Dispose(); // completes the pipe, so the other side reads end-of-stream
                read.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>Fake pods: port-forwards connect to an "upper-casing echo server"; exec is scripted by the test.</summary>
internal sealed class FakePodStreams : IPodStreams
{
    public List<(string Pod, int Port)> Tunnels { get; } = [];
    public Func<string, Exception?> FailFor { get; set; } = _ => null;
    public Func<ExecChannels>? Exec { get; set; }
    public List<IReadOnlyList<string>> ExecCommands { get; } = [];

    public Task<Stream> OpenPortForwardAsync(string ns, string pod, int port, CancellationToken cancellationToken = default)
    {
        lock (Tunnels) Tunnels.Add((pod, port));
        if (FailFor(pod) is { } failure)
        {
            throw failure;
        }

        var (client, server) = DuplexPipe.Create();
        _ = Task.Run(async () =>
        {
            var buffer = new byte[1024];
            int read;
            while ((read = await server.ReadAsync(buffer)) > 0)
            {
                var reply = Encoding.ASCII.GetBytes($"{pod}:{port}:{Encoding.ASCII.GetString(buffer, 0, read).ToUpperInvariant()}");
                await server.WriteAsync(reply);
                await server.FlushAsync();
            }

            server.Dispose();
        });
        return Task.FromResult(client);
    }

    public Task<ExecChannels> OpenExecAsync(string ns, string pod, string? container, IReadOnlyList<string> command, bool tty, CancellationToken cancellationToken = default)
    {
        ExecCommands.Add(command);
        return Task.FromResult(Exec!());
    }
}

public class PortForwardManagerTests
{
    private static async Task<string> RoundTripAsync(int port, string message)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(message));
        var buffer = new byte[1024];
        var read = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        return Encoding.ASCII.GetString(buffer, 0, read);
    }

    private static PortForwardRequest Request(Func<CancellationToken, Task<(string, int)>> resolve, int localPort = 0) =>
        new("dev", "shop", "svc/web", 80, localPort, resolve);

    [Fact]
    public async Task ForwardsBytesBothWays()
    {
        var streams = new FakePodStreams();
        await using var manager = new PortForwardManager(_ => streams);

        var forward = manager.Start(Request(_ => Task.FromResult(("web-1", 8080))));

        Assert.True(forward.LocalPort > 0);
        Assert.Equal("web-1:8080:HELLO", await RoundTripAsync(forward.LocalPort, "hello"));
        await Eventually.TrueAsync(() => forward.TotalConnections == 1 && forward.BytesToPod == 5 && forward.BytesFromPod == 16);
        Assert.Equal("web-1", forward.LastPod);
    }

    [Fact]
    public async Task EachConnection_ResolvesThePodAgain()
    {
        var streams = new FakePodStreams();
        await using var manager = new PortForwardManager(_ => streams);
        var pods = new Queue<string>(["web-1", "web-2"]); // e.g. web-1 was replaced between connections

        var forward = manager.Start(Request(_ => Task.FromResult((pods.Dequeue(), 8080))));

        Assert.StartsWith("web-1:", await RoundTripAsync(forward.LocalPort, "a"));
        Assert.StartsWith("web-2:", await RoundTripAsync(forward.LocalPort, "b"));
        Assert.Equal(["web-1", "web-2"], streams.Tunnels.Select(t => t.Pod));
    }

    [Fact]
    public async Task FailedConnection_IsReported_AndTheForwardKeepsListening()
    {
        var streams = new FakePodStreams { FailFor = pod => pod == "broken" ? new InvalidOperationException("pod not found") : null };
        await using var manager = new PortForwardManager(_ => streams);
        var pods = new Queue<string>(["broken", "web-1"]);
        var forward = manager.Start(Request(_ => Task.FromResult((pods.Dequeue(), 8080))));

        using (var first = new TcpClient())
        {
            await first.ConnectAsync("127.0.0.1", forward.LocalPort);
            var read = await first.GetStream().ReadAsync(new byte[10]).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, read); // closed by us
        }

        await Eventually.TrueAsync(() => forward.LastError == "pod not found");
        Assert.StartsWith("web-1:", await RoundTripAsync(forward.LocalPort, "retry"));
        await Eventually.TrueAsync(() => forward.LastError is null);
    }

    [Fact]
    public async Task LocalPortInUse_FailsImmediately()
    {
        await using var manager = new PortForwardManager(_ => new FakePodStreams());
        var first = manager.Start(Request(_ => Task.FromResult(("web-1", 8080))));

        var error = Assert.Throws<InvalidOperationException>(() => manager.Start(Request(_ => Task.FromResult(("web-1", 8080)), first.LocalPort)));

        Assert.Contains("already in use", error.Message);
        Assert.Single(manager.Forwards);
    }

    [Fact]
    public async Task Stop_ClosesTheListener()
    {
        await using var manager = new PortForwardManager(_ => new FakePodStreams());
        var forward = manager.Start(Request(_ => Task.FromResult(("web-1", 8080))));
        var changes = 0;
        manager.Changed += (_, _) => Interlocked.Increment(ref changes);

        await manager.StopAsync(forward.Id);

        Assert.Empty(manager.Forwards);
        Assert.Equal(PortForwardState.Stopped, forward.State);
        Assert.True(changes > 0);
        using var client = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => client.ConnectAsync("127.0.0.1", forward.LocalPort));
    }
}

public class PortForwardTargetsTests
{
    private static KubeObject Obj(string json, string kind, string apiVersion) => new(Json(json), kind, apiVersion);

    private const string ReadyPod = """
        {"metadata":{"name":"web-1","namespace":"shop","labels":{"app":"web"},"creationTimestamp":"2025-01-02T00:00:00Z"},
         "spec":{"containers":[{"name":"web","ports":[{"name":"http","containerPort":8080},{"containerPort":9090,"protocol":"UDP"}]}]},
         "status":{"phase":"Running","conditions":[{"type":"Ready","status":"True"}]}}
        """;

    [Fact]
    public void PortsOf_PodListsTcpContainerPorts()
    {
        var ports = PortForwardTargets.PortsOf(Obj(ReadyPod, "Pod", "v1"));

        Assert.Equal(["8080/TCP (http)"], ports.Select(p => p.Label));
    }

    [Fact]
    public void PortsOf_ServiceListsServicePortsWithTargets()
    {
        var service = Obj("""
            {"metadata":{"name":"web","namespace":"shop"},"spec":{"selector":{"app":"web"},"ports":[
              {"name":"http","port":80,"targetPort":"http"},{"port":443,"targetPort":8443},{"port":53,"protocol":"UDP"}]}}
            """, "Service", "v1");

        var ports = PortForwardTargets.PortsOf(service);

        Assert.Equal([(80, "http"), (443, "8443")], ports.Select(p => (p.Port, p.TargetPort)));
    }

    [Fact]
    public void PortsOf_DeploymentUsesItsPodTemplate()
    {
        var deployment = Obj("""
            {"metadata":{"name":"web"},"spec":{"selector":{"matchLabels":{"app":"web"}},
             "template":{"spec":{"containers":[{"name":"a","ports":[{"containerPort":3000}]},{"name":"b","ports":[{"containerPort":3000},{"containerPort":4000}]}]}}}}
            """, "Deployment", "apps/v1");

        Assert.Equal([3000, 4000], PortForwardTargets.PortsOf(deployment).Select(p => p.Port));
    }

    [Fact]
    public async Task Resolve_ServicePicksAReadyPodAndMapsTheNamedTargetPort()
    {
        var notReady = ReadyPod.Replace("web-1", "web-0").Replace("\"status\":\"True\"", "\"status\":\"False\"").Replace("2025-01-02", "2025-01-01");
        var other = ReadyPod.Replace("web-1", "api-1").Replace("\"app\":\"web\"", "\"app\":\"api\"");
        var api = new FakeKubeApi { OnGet = _ => Json($"{{\"items\":[{notReady},{ReadyPod},{other}]}}") };
        var service = Obj("""{"metadata":{"name":"web","namespace":"shop"},"spec":{"selector":{"app":"web"},"ports":[{"port":80,"targetPort":"http"}]}}""", "Service", "v1");

        var (pod, port) = await PortForwardTargets.ResolveAsync(api, service, PortForwardTargets.PortsOf(service).Single());

        Assert.Equal(("web-1", 8080), (pod, port));
        Assert.Equal("/api/v1/namespaces/shop/pods", api.Gets.Single());
    }

    [Fact]
    public async Task Resolve_NoMatchingPod_Throws()
    {
        var api = new FakeKubeApi { OnGet = _ => Json("""{"items":[]}""") };
        var service = Obj("""{"metadata":{"name":"web","namespace":"shop"},"spec":{"selector":{"app":"web"},"ports":[{"port":80}]}}""", "Service", "v1");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PortForwardTargets.ResolveAsync(api, service, PortForwardTargets.PortsOf(service).Single()));

        Assert.Contains("No running pod", error.Message);
    }

    [Theory]
    [InlineData("Pod", "v1", "pod/x")]
    [InlineData("Service", "v1", "svc/x")]
    [InlineData("Deployment", "apps/v1", "deploy/x")]
    [InlineData("StatefulSet", "apps/v1", "sts/x")]
    public void TargetOf_UsesKubectlShortNames(string kind, string apiVersion, string expected)
    {
        Assert.Equal(expected, PortForwardTargets.TargetOf(Obj("""{"metadata":{"name":"x"}}""", kind, apiVersion)));
    }

    [Fact]
    public void Kubectl_OmitsAnAnyFreeLocalPort()
    {
        Assert.Equal("kubectl port-forward --context dev -n shop svc/web 8080:80", PortForwardTargets.Kubectl("dev", "shop", "svc/web", 8080, 80));
        Assert.Equal("kubectl port-forward --context dev -n shop svc/web :80", PortForwardTargets.Kubectl("dev", "shop", "svc/web", 0, 80));
    }

    [Theory]
    [InlineData(80, 8080)]
    [InlineData(443, 8443)]
    [InlineData(5432, 5432)]
    public void SuggestLocalPort_AvoidsPrivilegedPorts(int remote, int local)
    {
        Assert.Equal(local, PortForwardTargets.SuggestLocalPort(remote));
    }

    [Fact]
    public void PodPort_UnknownNamedPort_Throws()
    {
        Assert.Throws<InvalidOperationException>(() =>
            PortForwardTargets.PodPort(Obj(ReadyPod, "Pod", "v1"), new ForwardablePort(80, null, "TCP", "metrics")));
    }
}

public class ExecTests
{
    [Theory]
    [InlineData("""{"metadata":{},"status":"Success"}""", true, 0)]
    [InlineData("""{"status":"Failure","message":"command terminated with non-zero exit code: 7","reason":"NonZeroExitCode","details":{"causes":[{"reason":"ExitCode","message":"7"}]}}""", false, 7)]
    [InlineData("", true, 0)]
    public void Status_IsParsed(string json, bool success, int exitCode)
    {
        var status = ExecStatus.Parse(json);

        Assert.Equal(success, status.Success);
        Assert.Equal(exitCode, status.ExitCode);
    }

    [Fact]
    public void Status_WithoutExitCode_KeepsTheMessage()
    {
        var status = ExecStatus.Parse("""{"status":"Failure","message":"exec: \"bash\": executable file not found in $PATH"}""");

        Assert.False(status.Success);
        Assert.Null(status.ExitCode);
        Assert.Contains("executable file not found", status.Message);
    }

    [Fact]
    public async Task Session_DecodesUtf8SplitAcrossReads_SendsInputAndResizes_AndReportsExit()
    {
        var (processSide, sessionOutput) = DuplexPipe.Create();
        var (sessionInput, processInput) = DuplexPipe.Create();
        var resizes = new List<(int, int)>();
        var exited = new TaskCompletionSource<ExecStatus>();
        var streams = new FakePodStreams
        {
            Exec = () => new ExecChannels(sessionOutput, sessionInput, (c, r) => { resizes.Add((c, r)); return Task.CompletedTask; }, exited.Task, () => { })
        };
        await using var session = new ExecSession(streams, "shop", "web-1", "web");
        var output = new StringBuilder();
        session.Output += s => { lock (output) output.Append(s); };
        var ended = new TaskCompletionSource();
        session.StateChanged += s => { if (s.State == ExecState.Exited) ended.TrySetResult(); };

        await session.StartAsync(120, 40);
        Assert.Equal(ExecState.Running, session.State);
        Assert.Equal(ExecSession.DefaultShell, streams.ExecCommands.Single());

        var bytes = Encoding.UTF8.GetBytes("héllo ✓");
        await processSide.WriteAsync(bytes.AsMemory(0, 2)); // splits the 2-byte "é"
        await processSide.FlushAsync();
        await Task.Delay(50);
        await processSide.WriteAsync(bytes.AsMemory(2));
        await processSide.FlushAsync();

        await session.SendAsync("ls\r");
        var typed = new byte[3];
        await processInput.ReadExactlyAsync(typed);
        await session.ResizeAsync(100, 30);

        processSide.Dispose();
        exited.SetResult(new ExecStatus(false, 2, "exit 2"));
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("héllo ✓", output.ToString());
        Assert.Equal("ls\r", Encoding.ASCII.GetString(typed));
        Assert.Equal([(120, 40), (100, 30)], resizes);
        Assert.Equal(2, session.Result!.ExitCode);
    }

    [Fact]
    public async Task Session_ConnectFailure_IsReported()
    {
        var streams = new FakePodStreams { Exec = () => throw new InvalidOperationException("container not found") };
        await using var session = new ExecSession(streams, "shop", "web-1", "nope");

        await session.StartAsync(80, 24);

        Assert.Equal(ExecState.Failed, session.State);
        Assert.Contains("container not found", session.Result!.Message);
    }
}
