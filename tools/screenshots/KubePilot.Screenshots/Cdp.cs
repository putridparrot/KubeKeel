using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KubePilot.Screenshots;

/// <summary>Just enough of the Chrome DevTools Protocol to drive one page of a headless Edge/Chrome.</summary>
internal sealed class Cdp : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _stop = new();
    private int _nextId;

    public static async Task<Cdp> ConnectAsync(int port, TimeSpan timeout)
    {
        using var http = new HttpClient();
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                var targets = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list"))!.AsArray();
                if (targets.FirstOrDefault(t => (string?)t!["type"] == "page")?["webSocketDebuggerUrl"]?.GetValue<string>() is { } url)
                {
                    var cdp = new Cdp();
                    await cdp._socket.ConnectAsync(new Uri(url), CancellationToken.None);
                    _ = cdp.ReceiveLoopAsync();
                    return cdp;
                }
            }
            catch (HttpRequestException) when (DateTime.UtcNow < until)
            {
                // the browser is still starting
            }

            if (DateTime.UtcNow >= until)
            {
                throw new TimeoutException("The browser's DevTools endpoint didn't come up.");
            }

            await Task.Delay(250);
        }
    }

    public async Task<JsonElement> SendAsync(string method, object? parameters = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var done = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = done;
        var json = JsonSerializer.Serialize(new { id, method, @params = parameters ?? new { } });
        await _socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    /// <summary>Runs JavaScript in the page and returns its (JSON) value; promises are awaited.</summary>
    public async Task<JsonElement?> EvalAsync(string expression)
    {
        var result = await SendAsync("Runtime.evaluate", new { expression, awaitPromise = true, returnByValue = true });
        if (result.TryGetProperty("exceptionDetails", out var error))
        {
            throw new InvalidOperationException($"Script failed: {error}");
        }

        return result.GetProperty("result").TryGetProperty("value", out var value) ? value : null;
    }

    /// <summary>Polls <paramref name="condition"/> (a JS expression) until it's true.</summary>
    public async Task WaitForAsync(string condition, TimeSpan timeout, string what)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (await EvalAsync($"!!({condition})") is { ValueKind: JsonValueKind.True })
            {
                return;
            }

            await Task.Delay(250);
        }

        throw new TimeoutException($"Timed out waiting for {what}.");
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[1 << 16];
        var message = new MemoryStream();
        try
        {
            while (_socket.State == WebSocketState.Open && !_stop.IsCancellationRequested)
            {
                var part = await _socket.ReceiveAsync(buffer, _stop.Token);
                message.Write(buffer, 0, part.Count);
                if (!part.EndOfMessage)
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(message.ToArray());
                message.SetLength(0);
                var root = doc.RootElement;
                if (root.TryGetProperty("id", out var idElement) && _pending.TryRemove(idElement.GetInt32(), out var waiter))
                {
                    if (root.TryGetProperty("error", out var error))
                    {
                        waiter.SetException(new InvalidOperationException(error.ToString()));
                    }
                    else
                    {
                        waiter.SetResult(root.GetProperty("result").Clone());
                    }
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException)
        {
            // closing
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _socket.Abort();
        _socket.Dispose();
        await Task.CompletedTask;
    }
}
