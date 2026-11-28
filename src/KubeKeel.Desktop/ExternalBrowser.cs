using System.Diagnostics;

using KubeKeel.Services;

namespace KubeKeel.Desktop;

/// <summary>Desktop implementation: hands the URL to the OS (shell execute / xdg-open / open).</summary>
internal sealed class ExternalBrowser : IExternalBrowser
{
    public void Open(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"Not an http(s) URL: {url}", nameof(url));
        }

        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        else
        {
            Process.Start(new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open", uri.AbsoluteUri) { UseShellExecute = false });
        }
    }
}
