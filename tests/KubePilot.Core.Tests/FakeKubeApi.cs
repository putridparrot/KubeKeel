using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using KubePilot.Api;

namespace KubePilot.Core.Tests;

/// <summary>
/// A scripted <see cref="IKubeApi"/>: GETs are answered by <see cref="OnGet"/>, and each watch the code under
/// test opens is handed to the test (via <see cref="NextWatchAsync"/>) to push events into or end.
/// </summary>
internal sealed class FakeKubeApi : IKubeApi
{
    private readonly Channel<FakeWatch> _opened = Channel.CreateUnbounded<FakeWatch>();

    public Func<string, JsonElement> OnGet { get; set; } = path => throw new InvalidOperationException($"Unexpected GET {path}");

    /// <summary>Optionally fails a watch as it's opened (e.g. with a 410), instead of handing it to the test.</summary>
    public Func<string, Exception?> OnWatchOpen { get; set; } = _ => null;

    public ConcurrentQueue<string> Gets { get; } = new();
    public ConcurrentQueue<string> Watches { get; } = new();

    public Task<JsonElement> GetAsync(string pathAndQuery, CancellationToken cancellationToken = default)
    {
        Gets.Enqueue(pathAndQuery);
        return Task.FromResult(OnGet(pathAndQuery));
    }

    public async IAsyncEnumerable<WatchEvent> WatchAsync(string pathAndQuery,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Watches.Enqueue(pathAndQuery);
        if (OnWatchOpen(pathAndQuery) is { } failure)
        {
            throw failure;
        }

        var watch = new FakeWatch(pathAndQuery);
        await _opened.Writer.WriteAsync(watch, cancellationToken);

        await foreach (var change in watch.Events.Reader.ReadAllAsync(cancellationToken))
        {
            yield return change;
        }
    }

    public Func<FakePatch, JsonElement> OnPatch { get; set; } = patch => throw new InvalidOperationException($"Unexpected PATCH {patch.Path}");

    public ConcurrentQueue<FakePatch> Patches { get; } = new();

    public Task<JsonElement> PatchAsync(string pathAndQuery, string contentType, string body, CancellationToken cancellationToken = default)
    {
        var patch = new FakePatch(pathAndQuery, contentType, body);
        Patches.Enqueue(patch);
        Requests.Enqueue(new FakeRequest("PATCH", pathAndQuery, body, contentType));
        return Task.FromResult(OnPatch(patch));
    }

    public Func<FakeRequest, JsonElement> OnPost { get; set; } = request => Json("{}");
    public Func<FakeRequest, JsonElement> OnDelete { get; set; } = request => Json("{}");

    /// <summary>Every PATCH, POST and DELETE, in order.</summary>
    public ConcurrentQueue<FakeRequest> Requests { get; } = new();

    public Task<JsonElement> PostAsync(string pathAndQuery, string body, CancellationToken cancellationToken = default)
    {
        var request = new FakeRequest("POST", pathAndQuery, body);
        Requests.Enqueue(request);
        return Task.FromResult(OnPost(request));
    }

    public Task<JsonElement> DeleteAsync(string pathAndQuery, string? body = null, CancellationToken cancellationToken = default)
    {
        var request = new FakeRequest("DELETE", pathAndQuery, body);
        Requests.Enqueue(request);
        return Task.FromResult(OnDelete(request));
    }

    private readonly Channel<FakeLogStream> _logStreams = Channel.CreateUnbounded<FakeLogStream>();

    /// <summary>Optionally fails a line stream as it's opened.</summary>
    public Func<string, Exception?> OnStreamOpen { get; set; } = _ => null;

    public ConcurrentQueue<string> Streams { get; } = new();

    public async IAsyncEnumerable<string> StreamLinesAsync(string pathAndQuery,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Streams.Enqueue(pathAndQuery);
        if (OnStreamOpen(pathAndQuery) is { } failure)
        {
            throw failure;
        }

        var stream = new FakeLogStream(pathAndQuery);
        await _logStreams.Writer.WriteAsync(stream, cancellationToken);

        await foreach (var line in stream.Lines.Reader.ReadAllAsync(cancellationToken))
        {
            yield return line;
        }
    }

    /// <summary>Waits for the code under test to open its next line stream (e.g. pod logs).</summary>
    public async Task<FakeLogStream> NextStreamAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await _logStreams.Reader.ReadAsync(timeout.Token);
    }

    /// <summary>Waits for the code under test to open its next watch.</summary>
    public async Task<FakeWatch> NextWatchAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await _opened.Reader.ReadAsync(timeout.Token);
    }

    public static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public static JsonElement List(string resourceVersion, string? continueToken = null, params string[] items)
    {
        var continuePart = continueToken is null ? "" : $",\"continue\":\"{continueToken}\"";
        return Json($$$"""{"metadata":{"resourceVersion":"{{{resourceVersion}}}"{{{continuePart}}}},"items":[{{{string.Join(",", items)}}}]}""");
    }

    public static string Pod(string name, string ns = "default", string resourceVersion = "1", string phase = "Running") =>
        """{"metadata":{"name":"NAME","namespace":"NS","resourceVersion":"RV","creationTimestamp":"2025-01-01T00:00:00Z"},"status":{"phase":"PHASE"}}"""
            .Replace("NAME", name).Replace("NS", ns).Replace("RV", resourceVersion).Replace("PHASE", phase);

    public static string Status(HttpStatusCode code, string message = "error") =>
        $$"""{"kind":"Status","code":{{(int)code}},"message":"{{message}}"}""";
}

internal sealed class FakeWatch(string path)
{
    public string Path { get; } = path;
    public Channel<WatchEvent> Events { get; } = Channel.CreateUnbounded<WatchEvent>();

    public void Send(string type, string json) => Events.Writer.TryWrite(new WatchEvent(type, FakeKubeApi.Json(json)));

    /// <summary>The server closing the stream normally (e.g. timeoutSeconds elapsed).</summary>
    public void End() => Events.Writer.TryComplete();

    /// <summary>The connection dropping.</summary>
    public void Fail(Exception exception) => Events.Writer.TryComplete(exception);
}

internal sealed record FakeRequest(string Method, string Path, string? Body, string? ContentType = null)
{
    public JsonElement BodyJson => FakeKubeApi.Json(Body!);
    public override string ToString() => $"{Method} {Path}";
}

internal sealed record FakePatch(string Path, string ContentType, string Body)
{
    public JsonElement BodyJson => FakeKubeApi.Json(Body);
}

internal sealed class FakeLogStream(string path)
{
    public string Path { get; } = path;
    public Channel<string> Lines { get; } = Channel.CreateUnbounded<string>();

    public void Send(params string[] lines)
    {
        foreach (var line in lines)
        {
            Lines.Writer.TryWrite(line);
        }
    }

    public void End() => Lines.Writer.TryComplete();
    public void Fail(Exception exception) => Lines.Writer.TryComplete(exception);
}

internal static class Eventually
{
    public static async Task TrueAsync(Func<bool> condition, string because = "condition was not met in time")
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail(because);
            }

            await Task.Delay(10);
        }
    }
}
