namespace KubeKeel.Services;

/// <summary>
/// Saves text to a file the user picks (a native Save dialog). Platform-specific, so the host registers it; when it
/// doesn't, views hide their save/download buttons.
/// </summary>
public interface IFileSaver
{
    /// <summary>Asks where to save <paramref name="content"/> and writes it there.</summary>
    /// <returns>The path written, or null if the user cancelled.</returns>
    Task<string?> SaveTextAsync(string title, string suggestedFileName, string content);
}
