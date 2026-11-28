using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Physical;
using Microsoft.Extensions.Primitives;

namespace KubePilot.Desktop;

/// <summary>
/// Resolves files using the build-time static web assets manifest
/// (<c>{App}.staticwebassets.runtime.json</c>). During development, assets from referenced
/// Razor class libraries and packages (<c>_content/...</c>) are only described by that manifest
/// and not copied into the output wwwroot, and Photino doesn't read it itself. In published
/// builds the manifest isn't present and the assets are physically in wwwroot, so the caller
/// falls back to a plain <see cref="PhysicalFileProvider"/>.
/// </summary>
internal sealed class StaticWebAssetsFileProvider : IFileProvider
{
    private readonly string[] _contentRoots;
    private readonly Node _root;

    private StaticWebAssetsFileProvider(string[] contentRoots, Node root)
    {
        _contentRoots = contentRoots;
        _root = root;
    }

    public static IFileProvider Create(string webRoot)
    {
        var physical = new PhysicalFileProvider(Directory.Exists(webRoot) ? webRoot : AppContext.BaseDirectory);

        var assemblyName = typeof(StaticWebAssetsFileProvider).Assembly.GetName().Name;
        var manifestPath = Path.Combine(AppContext.BaseDirectory, $"{assemblyName}.staticwebassets.runtime.json");
        if (!File.Exists(manifestPath))
        {
            return physical;
        }

        try
        {
            var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestPath));
            if (manifest?.ContentRoots is { } roots && manifest.Root is { } root)
            {
                return new CompositeFileProvider(new StaticWebAssetsFileProvider(roots, root), physical);
            }
        }
        catch (JsonException)
        {
            // unreadable manifest: behave as a published app
        }

        return physical;
    }

    public IFileInfo GetFileInfo(string subpath)
    {
        var segments = subpath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var node = _root;

        for (var i = 0; i < segments.Length; i++)
        {
            // a pattern on this node (e.g. "**") maps the rest of the path straight onto a content root
            if (TryPatterns(node, segments, i) is { } fromPattern)
            {
                return fromPattern;
            }

            if (node.Children is null || !node.Children.TryGetValue(segments[i], out var child) || child is null)
            {
                return new NotFoundFileInfo(subpath);
            }

            node = child;
        }

        if (node.Asset is { } asset && asset.ContentRootIndex < _contentRoots.Length)
        {
            var file = new FileInfo(Path.Combine(_contentRoots[asset.ContentRootIndex], asset.SubPath));
            if (file.Exists)
            {
                return new PhysicalFileInfo(file);
            }
        }

        return new NotFoundFileInfo(subpath);
    }

    private IFileInfo? TryPatterns(Node node, string[] segments, int index)
    {
        if (node.Patterns is null)
        {
            return null;
        }

        var relative = Path.Combine(segments[index..]);
        foreach (var pattern in node.Patterns)
        {
            if (pattern.ContentRootIndex >= _contentRoots.Length)
            {
                continue;
            }

            var file = new FileInfo(Path.Combine(_contentRoots[pattern.ContentRootIndex], relative));
            if (file.Exists)
            {
                return new PhysicalFileInfo(file);
            }
        }

        return null;
    }

    public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;

    public IChangeToken Watch(string filter) => NullChangeToken.Singleton;

    private sealed record Manifest(string[]? ContentRoots, Node? Root);

    private sealed record Node(Dictionary<string, Node?>? Children, AssetRef? Asset, PatternRef[]? Patterns);

    private sealed record AssetRef(int ContentRootIndex, string SubPath);

    private sealed record PatternRef(int ContentRootIndex, string Pattern, int Depth);
}
