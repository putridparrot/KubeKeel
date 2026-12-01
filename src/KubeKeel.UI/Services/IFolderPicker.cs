namespace KubeKeel.Services;

/// <summary>The OS's folder picker, where the host has one (optional: without it, a path is typed).</summary>
public interface IFolderPicker
{
    /// <returns>The folder picked, or null if the user cancelled.</returns>
    Task<string?> PickFolderAsync(string title);
}
