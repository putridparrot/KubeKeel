namespace KubeKeel.Services;

/// <summary>Opens a URL in the user's default browser (outside the app's web view).</summary>
public interface IExternalBrowser
{
    void Open(string url);

    /// <summary>Shows a folder in the system's file manager (the log folder).</summary>
    void OpenFolder(string path) => throw new NotSupportedException();
}
