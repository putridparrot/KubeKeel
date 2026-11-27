using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using KubePilot.Api;
using KubePilot.Clusters;
using KubePilot.Extensions;

namespace KubePilot.Resources;

public interface IResourceColumnResolver
{
    /// <summary>The columns to show for a type in a context: built-in, the CRD's printer columns, or defaults.</summary>
    Task<IReadOnlyList<ResourceColumn>> GetColumnsAsync(string contextName, ResourceType type, CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves list columns. Built-in kinds use <see cref="ResourceColumns"/>; custom resources use their CRD's
/// <c>additionalPrinterColumns</c> for the served version, like kubectl. Anything else gets Name/Age.
/// </summary>
public sealed class ResourceColumnResolver : IResourceColumnResolver
{
    private readonly Func<string, IKubeApi> _apiFor;
    private readonly ConcurrentDictionary<string, IReadOnlyList<ResourceColumn>> _cache = new(StringComparer.Ordinal);

    public ResourceColumnResolver(IClusterManager clusterManager)
        : this(context => clusterManager.GetConnection(context).Api)
    {
        clusterManager.ContextsChanged += (_, _) => _cache.Clear();
    }

    public ResourceColumnResolver(Func<string, IKubeApi> apiFor) => _apiFor = apiFor;

    public async Task<IReadOnlyList<ResourceColumn>> GetColumnsAsync(string contextName, ResourceType type, CancellationToken cancellationToken = default)
    {
        if (ResourceColumns.TryGetBuiltIn(type, out var builtIn))
        {
            return builtIn;
        }

        if (type.IsCore)
        {
            return ResourceColumns.Default(type);
        }

        var key = $"{contextName}|{type.GroupVersion}|{type.Plural}";
        if (_cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        IReadOnlyList<ResourceColumn> columns;
        try
        {
            var crd = await _apiFor(contextName).GetAsync(
                $"/apis/apiextensions.k8s.io/v1/customresourcedefinitions/{Uri.EscapeDataString($"{type.Plural}.{type.Group}")}",
                cancellationToken);
            columns = FromCrd(type, crd);
        }
        catch (KubeApiException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            // not a CRD (e.g. an aggregated API) or not allowed to read CRDs: defaults, and remember that
            columns = ResourceColumns.Default(type);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return ResourceColumns.Default(type); // transient: don't cache, try again next time
        }

        _cache[key] = columns;
        return columns;
    }

    /// <summary>
    /// Builds columns from a CRD: Name, then each priority-0 printer column for the type's version
    /// (kubectl's default view). Without printer columns, Name/Age.
    /// </summary>
    public static IReadOnlyList<ResourceColumn> FromCrd(ResourceType type, JsonElement crd)
    {
        var version = crd.TryGetProperty("spec", out var spec) && spec.TryGetProperty("versions", out var versions)
            ? versions.EnumerateArray().FirstOrDefault(v => v.TryGetProperty("name", out var n) && n.GetString() == type.Version)
            : default;

        if (version.ValueKind != JsonValueKind.Object ||
            !version.TryGetProperty("additionalPrinterColumns", out var printerColumns) ||
            printerColumns.ValueKind != JsonValueKind.Array ||
            printerColumns.GetArrayLength() == 0)
        {
            return ResourceColumns.Default(type);
        }

        var columns = new List<ResourceColumn> { ResourceColumns.Name };
        foreach (var column in printerColumns.EnumerateArray())
        {
            var priority = column.TryGetProperty("priority", out var p) && p.TryGetInt32(out var value) ? value : 0;
            if (priority != 0 ||
                !column.TryGetProperty("name", out var nameElement) || nameElement.GetString() is not { } name ||
                !column.TryGetProperty("jsonPath", out var pathElement) || pathElement.GetString() is not { } jsonPath)
            {
                continue;
            }

            var columnType = column.TryGetProperty("type", out var t) ? t.GetString() : "string";
            columns.Add(PrinterColumn(name, jsonPath, columnType));
        }

        return ResourceColumns.WithNamespace(type, columns);
    }

    private static ResourceColumn PrinterColumn(string name, string jsonPath, string? columnType)
    {
        var title = TitleCase(name);

        // the creation timestamp is the usual "Age" column; reuse ours so it sorts by time
        if (jsonPath.Trim() == ".metadata.creationTimestamp")
        {
            return ResourceColumns.Age with { Title = title };
        }

        string? Text(KubeObject o)
        {
            try
            {
                return JsonPathLite.EvaluateText(o.Json, jsonPath);
            }
            catch (FormatException)
            {
                return "<unsupported path>";
            }
        }

        return columnType switch
        {
            "date" => new ResourceColumn(title,
                o => ParseTime(Text(o)) is { } time ? ((DateTime?)time.UtcDateTime).ToAge() : Text(o),
                o => ParseTime(Text(o)) is { } time ? -time.ToUnixTimeSeconds() : null),
            "integer" or "number" => new ResourceColumn(title, Text,
                o => decimal.TryParse(Text(o), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null),
            _ => new ResourceColumn(title, Text)
        };
    }

    // printer column names are usually upper/kebab case ("READY", "Last-Seen"); show them like our other titles
    private static string TitleCase(string name)
    {
        var allCaps = !name.Any(char.IsLower);
        var words = name.Split(['-', '_', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => !allCaps || w.Length <= 2 ? w : char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant());
        return string.Join(" ", words);
    }

    private static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;
}
