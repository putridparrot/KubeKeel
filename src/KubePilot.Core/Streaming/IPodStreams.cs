using System.Text.Json;

namespace KubePilot.Streaming;

/// <summary>
/// The pod streaming protocols (port-forward and exec), behind an interface so the logic that uses them can be
/// tested without a cluster.
/// </summary>
public interface IPodStreams
{
    /// <summary>Opens one tunnelled TCP connection to a port on a pod. Dispose the stream to close it.</summary>
    Task<Stream> OpenPortForwardAsync(string ns, string pod, int port, CancellationToken cancellationToken = default);

    /// <summary>Runs a command in a container with stdin/stdout attached.</summary>
    Task<ExecChannels> OpenExecAsync(string ns, string pod, string? container, IReadOnlyList<string> command, bool tty,
        CancellationToken cancellationToken = default);
}

/// <summary>The streams of a running exec. With a TTY, stderr is merged into <see cref="Output"/>.</summary>
public sealed class ExecChannels(Stream output, Stream input, Func<int, int, Task> resize, Task<ExecStatus> status, Action dispose)
    : IAsyncDisposable
{
    /// <summary>The process's output (read until it returns 0 bytes).</summary>
    public Stream Output { get; } = output;

    /// <summary>The process's stdin.</summary>
    public Stream Input { get; } = input;

    /// <summary>Completes when the process exits (or the connection fails).</summary>
    public Task<ExecStatus> Status { get; } = status;

    /// <summary>Tells the TTY its new size in columns and rows.</summary>
    public Task ResizeAsync(int columns, int rows) => resize(columns, rows);

    public ValueTask DisposeAsync()
    {
        dispose();
        return ValueTask.CompletedTask;
    }
}

/// <param name="Success">The process exited with code 0.</param>
/// <param name="ExitCode">The exit code, when the server reports one.</param>
/// <param name="Message">The server's explanation for a failure (e.g. "executable file not found").</param>
public sealed record ExecStatus(bool Success, int? ExitCode, string? Message)
{
    /// <summary>
    /// Parses the Status object sent on the exec error channel when the process ends:
    /// <c>{"status":"Success"}</c>, or Failure with reason NonZeroExitCode and the code in details.causes.
    /// </summary>
    public static ExecStatus Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new ExecStatus(true, 0, null); // older servers send nothing on success
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var status = root.TryGetProperty("status", out var s) ? s.GetString() : null;
            if (status == "Success")
            {
                return new ExecStatus(true, 0, null);
            }

            int? exitCode = null;
            if (root.TryGetProperty("details", out var details) && details.TryGetProperty("causes", out var causes))
            {
                foreach (var cause in causes.EnumerateArray())
                {
                    if (cause.TryGetProperty("reason", out var reason) && reason.GetString() == "ExitCode" &&
                        cause.TryGetProperty("message", out var message) && int.TryParse(message.GetString(), out var code))
                    {
                        exitCode = code;
                    }
                }
            }

            var text = root.TryGetProperty("message", out var m) ? m.GetString() : null;
            return new ExecStatus(false, exitCode, text);
        }
        catch (JsonException)
        {
            return new ExecStatus(false, null, json.Trim());
        }
    }
}
