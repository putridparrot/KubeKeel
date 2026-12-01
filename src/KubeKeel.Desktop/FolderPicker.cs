using KubeKeel.Services;
using Microsoft.Extensions.DependencyInjection;
using Photino.Blazor;

namespace KubeKeel.Desktop;

/// <summary>Desktop implementation: the OS's folder dialog (through Photino), starting in ~/.kube.</summary>
internal sealed class FolderPicker(IServiceProvider services) : IFolderPicker
{
    public async Task<string?> PickFolderAsync(string title)
    {
        // resolved on use: the window only exists once the app is built
        var window = services.GetRequiredService<PhotinoBlazorApp>().MainWindow;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var kube = Path.Combine(home, ".kube");
        var folders = await window.ShowOpenFolderAsync(title, Directory.Exists(kube) ? kube : home, false);
        return folders?.FirstOrDefault(f => !string.IsNullOrWhiteSpace(f));
    }
}
