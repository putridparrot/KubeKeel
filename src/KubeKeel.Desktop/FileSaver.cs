using System.Text;
using KubeKeel.Services;
using Microsoft.Extensions.DependencyInjection;
using Photino.Blazor;

namespace KubeKeel.Desktop;

/// <summary>Desktop implementation: the OS's Save dialog (through Photino), starting in the user's Downloads folder.</summary>
internal sealed class FileSaver(IServiceProvider services) : IFileSaver
{
    public Task<string?> SaveTextAsync(string title, string suggestedFileName, string content) =>
        SaveAsync(title, suggestedFileName, async (stream, token) =>
        {
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
            await stream.WriteAsync(bytes, token);
        });

    public async Task<string?> SaveAsync(string title, string suggestedFileName, Func<Stream, CancellationToken, Task> write,
        CancellationToken cancellationToken = default)
    {
        if (await AskAsync(title, suggestedFileName) is not { } path)
        {
            return null;
        }

        try
        {
            await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await write(file, cancellationToken);
            }

            return path;
        }
        catch
        {
            TryDelete(path); // don't leave half a dump behind
            throw;
        }
    }

    private async Task<string?> AskAsync(string title, string suggestedFileName)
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
        return !Path.HasExtension(path) && extension.Length > 0 ? path + "." + extension : path;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // in use or gone: leave it
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
