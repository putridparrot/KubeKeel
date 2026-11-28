using System.Text;

namespace KubePilot.Streaming;

public enum ExecState
{
    Connecting,
    Running,
    Exited,
    Failed
}

/// <summary>
/// An interactive shell in a container: output is decoded as UTF-8 (safely across chunk boundaries) and handed to
/// <see cref="Output"/>; input and resizes go to the process. Ends when the process exits.
/// </summary>
public sealed class ExecSession : IAsyncDisposable
{
    /// <summary>Prefers bash when the image has it, otherwise sh (most images have at least sh).</summary>
    public static readonly IReadOnlyList<string> DefaultShell =
        ["/bin/sh", "-c", "if command -v bash >/dev/null 2>&1; then exec bash; else exec sh; fi"];

    private readonly IPodStreams _streams;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _input = new(1, 1);
    private ExecChannels? _channels;
    private Task? _pump;

    public ExecSession(IPodStreams streams, string ns, string pod, string? container, IReadOnlyList<string>? command = null)
    {
        _streams = streams;
        Namespace = ns;
        Pod = pod;
        Container = container;
        Command = command ?? DefaultShell;
    }

    public string Namespace { get; }
    public string Pod { get; }
    public string? Container { get; }
    public IReadOnlyList<string> Command { get; }

    public ExecState State { get; private set; } = ExecState.Connecting;
    public ExecStatus? Result { get; private set; }

    /// <summary>Text from the process (called on a background thread).</summary>
    public event Action<string>? Output;

    /// <summary>The state changed (called on a background thread).</summary>
    public event Action<ExecSession>? StateChanged;

    public async Task StartAsync(int columns, int rows, CancellationToken cancellationToken = default)
    {
        try
        {
            _channels = await _streams.OpenExecAsync(Namespace, Pod, Container, Command, tty: true, cancellationToken);
            await _channels.ResizeAsync(columns, rows);
            SetState(ExecState.Running);
            _pump = Task.Run(() => PumpAsync(_channels, _stop.Token));
        }
        catch (Exception e)
        {
            Result = new ExecStatus(false, null, e.Message);
            SetState(ExecState.Failed);
        }
    }

    public async Task SendAsync(string text)
    {
        if (_channels is null || State != ExecState.Running)
        {
            return;
        }

        // keystrokes arrive as separate calls that may overlap; writes must not interleave or reorder
        await _input.WaitAsync();
        try
        {
            await _channels.Input.WriteAsync(Encoding.UTF8.GetBytes(text));
            await _channels.Input.FlushAsync();
        }
        catch (Exception)
        {
            // the process has gone; the pump reports how it ended
        }
        finally
        {
            _input.Release();
        }
    }

    public async Task ResizeAsync(int columns, int rows)
    {
        if (_channels is not null && State == ExecState.Running && columns > 0 && rows > 0)
        {
            try
            {
                await _channels.ResizeAsync(columns, rows);
            }
            catch (Exception)
            {
                // ignore: exiting
            }
        }
    }

    private async Task PumpAsync(ExecChannels channels, CancellationToken cancellationToken)
    {
        // a Decoder keeps the partial bytes of a multi-byte character that's split across two reads
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[8192];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await channels.Output.ReadAsync(bytes, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                var count = decoder.GetChars(bytes, 0, read, chars, 0, flush: false);
                if (count > 0)
                {
                    Output?.Invoke(new string(chars, 0, count));
                }
            }

            Result = await channels.Status.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            SetState(Result.Success || Result.ExitCode is not null ? ExecState.Exited : ExecState.Failed);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // closed by us
        }
        catch (Exception e)
        {
            Result = new ExecStatus(false, null, e.Message);
            SetState(ExecState.Failed);
        }
    }

    private void SetState(ExecState state)
    {
        State = state;
        StateChanged?.Invoke(this);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_channels is not null)
        {
            await _channels.DisposeAsync();
        }

        if (_pump is not null)
        {
            try
            {
                await _pump;
            }
            catch (Exception)
            {
                // closing
            }
        }

        _stop.Dispose();
    }
}
