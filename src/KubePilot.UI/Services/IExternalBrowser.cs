namespace KubePilot.Services;

/// <summary>Opens a URL in the user's default browser (outside the app's web view).</summary>
public interface IExternalBrowser
{
    void Open(string url);
}
