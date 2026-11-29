namespace KubeKeel.Services;

/// <summary>
/// Saves to a file the user picks (a native Save dialog). Platform-specific, so the host registers it; when it
/// doesn't, views hide their save/download buttons.
/// </summary>
public interface IFileSaver
{
    /// <summary>Asks where to save <paramref name="content"/> and writes it there.</summary>
    /// <returns>The path written, or null if the user cancelled.</returns>
    Task<string?> SaveTextAsync(string title, string suggestedFileName, string content);

    /// <summary>
    /// Asks where to save, then lets <paramref name="write"/> stream into the file (dumps, traces: never held in
    /// memory). If writing fails or is cancelled, the partial file is deleted.
    /// </summary>
    /// <returns>The path written, or null if the user cancelled the dialog.</returns>
    Task<string?> SaveAsync(string title, string suggestedFileName, Func<Stream, CancellationToken, Task> write,
        CancellationToken cancellationToken = default);
}
