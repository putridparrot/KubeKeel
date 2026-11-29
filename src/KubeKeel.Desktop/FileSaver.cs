using KubeKeel.Services;
using Microsoft.Extensions.DependencyInjection;
using Photino.Blazor;

namespace KubeKeel.Desktop;

/// <summary>Desktop implementation: the OS's Save dialog (through Photino), starting in the user's Downloads folder.</summary>
internal sealed class FileSaver(IServiceProvider services) : IFileSaver
{
    public async Task<string?> SaveTextAsync(string title, string suggestedFileName, string content)
    {
        // resolved on use: the window only exists once the app is built
        var window = services.GetRequiredService<PhotinoBlazorApp>().MainWindow;

        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var folder = Directory.Exists(downloads) ? downloads : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var extension = Path.GetExtension(suggestedFileName).TrimStart('.');
        var path = await window.ShowSaveFileAsync(title, Path.Combine(folder, suggestedFileName),
            [($"{extension.ToUpperInvariant()} files", [$"*.{extension}"]), ("All files", ["*.*"])]);
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        // some platforms' dialogs don't add the extension when the typed name has none
        if (!Path.HasExtension(path) && extension.Length > 0)
        {
            path += "." + extension;
        }

        await File.WriteAllTextAsync(path, content);
        return path;
    }
}
