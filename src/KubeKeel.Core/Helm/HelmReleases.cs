using System.IO.Compression;
using System.Text;
using System.Text.Json;
using KubeKeel.Api;
using KubeKeel.Resources;

namespace KubeKeel.Helm;

/// <summary>One revision of a Helm release, decoded from Helm's storage.</summary>
/// <param name="Values">The user-supplied values (helm get values), as YAML; empty when none.</param>
/// <param name="Storage">"Secret" or "ConfigMap" (Helm's storage driver), and the storage object's name.</param>
public sealed record HelmRelease(
    string Name,
    string Namespace,
    int Revision,
    string Status,
    string? Chart,
    string? ChartVersion,
    string? AppVersion,
    DateTimeOffset? FirstDeployed,
    DateTimeOffset? LastDeployed,
    string? Description,
    string? Notes,
    string Values,
    string Manifest,
    string Storage,
    string StorageName)
{
    public string Key => $"{Namespace}/{Name}";

    /// <summary>"chart-1.2.3", as helm list shows it.</summary>
    public string ChartLabel => Chart is null ? "" : ChartVersion is null ? Chart : $"{Chart}-{ChartVersion}";

    public bool IsFailed => Status is "failed";
    public bool IsPending => Status.StartsWith("pending", StringComparison.Ordinal);

    /// <summary>The chart's hooks (Jobs and the like run before or after an install/upgrade), with how their last run went.</summary>
    public IReadOnlyList<HelmHook> Hooks { get; init; } = [];
}

/// <summary>A Helm hook: an object (usually a Job) Helm runs at points in a release's life, outside its manifest.</summary>
/// <param name="Events">When it runs: pre-install, post-upgrade...</param>
/// <param name="Phase">How its last run went: Succeeded, Failed, Running, or Unknown when it hasn't run.</param>
public sealed record HelmHook(string Name, string Kind, IReadOnlyList<string> Events, string Phase, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt)
{
    public bool Failed => Phase == "Failed";
}

/// <summary>An object a release's manifest creates.</summary>
/// <param name="Namespace">As the manifest sets it; null means the release's namespace (for namespaced kinds).</param>
public sealed record ManifestObject(string ApiVersion, string Kind, string Name, string? Namespace);

/// <summary>A release with all the revisions Helm keeps (newest first).</summary>
public sealed record HelmReleaseHistory(HelmRelease Latest, IReadOnlyList<HelmRelease> Revisions);

/// <summary>
/// Reads Helm 3 releases without the helm CLI. Helm stores each revision as a Secret (default) or ConfigMap
/// labelled owner=helm, named sh.helm.release.v1.NAME.vREVISION, whose "release" key holds the release as
/// base64(gzip(JSON)); for a Secret, the Kubernetes API base64-encodes that again.
/// </summary>
public static class HelmReleases
{
    private const string Selector = "owner%3Dhelm";
    private static ReadOnlySpan<byte> GzipMagic => [0x1f, 0x8b, 0x08];

    /// <summary>All releases in <paramref name="ns"/> (or every namespace), newest revision first per release.</summary>
    /// <exception cref="KubeApiException">Listing both Secrets and ConfigMaps failed (e.g. forbidden).</exception>
    public static async Task<IReadOnlyList<HelmReleaseHistory>> ListAsync(IKubeApi api, string? ns, CancellationToken cancellationToken = default)
    {
        var prefix = ns is null ? "/api/v1" : $"/api/v1/namespaces/{Uri.EscapeDataString(ns)}";
        var secrets = TryGetAsync(api, $"{prefix}/secrets?labelSelector={Selector}", cancellationToken);
        var configMaps = TryGetAsync(api, $"{prefix}/configmaps?labelSelector={Selector}", cancellationToken);
        var lists = await Task.WhenAll(secrets, configMaps);

        if (lists.All(l => l.Error is not null))
        {
            throw lists[0].Error!;
        }

        var releases = new List<HelmRelease>();
        foreach (var (storage, list) in new[] { ("Secret", lists[0].List), ("ConfigMap", lists[1].List) })
        {
            if (list is { } l && l.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                releases.AddRange(items.EnumerateArray().Select(item => FromStorage(new KubeObject(item), storage)).OfType<HelmRelease>());
            }
        }

        return Group(releases);
    }

    /// <summary>Groups revisions into releases, newest revision first, releases by namespace then name.</summary>
    public static IReadOnlyList<HelmReleaseHistory> Group(IEnumerable<HelmRelease> releases) =>
        releases
            .GroupBy(r => r.Key)
            .Select(g => g.OrderByDescending(r => r.Revision).ToList())
            .Select(revisions => new HelmReleaseHistory(revisions[0], revisions))
            .OrderBy(h => h.Latest.Namespace, StringComparer.Ordinal)
            .ThenBy(h => h.Latest.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>Decodes one storage object; null when it isn't a readable Helm release.</summary>
    public static HelmRelease? FromStorage(KubeObject item, string storage)
    {
        var encoded = item.GetString("data", "release");
        if (encoded is null)
        {
            return null;
        }

        try
        {
            // a Secret's data is base64 on the wire; a ConfigMap's is the plain string Helm wrote
            var helmText = storage == "Secret" ? Encoding.UTF8.GetString(Convert.FromBase64String(encoded)) : encoded;
            return Decode(helmText, storage, item.Name);
        }
        catch (Exception e) when (e is FormatException or InvalidDataException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Decodes Helm's own encoding: base64 of (usually gzipped) release JSON.</summary>
    public static HelmRelease Decode(string helmText, string storage, string storageName)
    {
        var bytes = Convert.FromBase64String(helmText);
        if (bytes.AsSpan().StartsWith(GzipMagic))
        {
            using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
            using var plain = new MemoryStream();
            gzip.CopyTo(plain);
            bytes = plain.ToArray();
        }

        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        var info = Prop(root, "info");
        var meta = Prop(Prop(root, "chart"), "metadata");

        return new HelmRelease(
            Str(root, "name") ?? "",
            Str(root, "namespace") ?? "",
            Prop(root, "version") is { ValueKind: JsonValueKind.Number } v ? v.GetInt32() : 0,
            Str(info, "status") ?? "unknown",
            Str(meta, "name"),
            Str(meta, "version"),
            Str(meta, "appVersion"),
            Time(Str(info, "first_deployed")),
            Time(Str(info, "last_deployed")),
            Str(info, "description"),
            Str(info, "notes"),
            Prop(root, "config") is { ValueKind: JsonValueKind.Object } config && config.EnumerateObject().Any() ? KubeObject.YamlOf(config) : "",
            Str(root, "manifest") ?? "",
            storage,
            storageName)
        {
            Hooks = Prop(root, "hooks") is { ValueKind: JsonValueKind.Array } hooks
                ? hooks.EnumerateArray().Select(h => new HelmHook(
                    Str(h, "name") ?? "",
                    Str(h, "kind") ?? "",
                    Prop(h, "events") is { ValueKind: JsonValueKind.Array } events ? events.EnumerateArray().Select(e => e.GetString() ?? "").ToList() : [],
                    Str(Prop(h, "last_run"), "phase") is { Length: > 0 } phase ? phase : "Unknown",
                    Time(Str(Prop(h, "last_run"), "started_at")),
                    Time(Str(Prop(h, "last_run"), "completed_at")))).ToList()
                : []
        };
    }

    /// <summary>
    /// The objects a release's manifest creates (kind, name, and namespace when the manifest sets one; a namespaced
    /// object without one goes in the release's namespace). Documents that don't parse are skipped.
    /// </summary>
    public static IReadOnlyList<ManifestObject> ManifestObjects(string manifest)
    {
        IReadOnlyList<System.Text.Json.Nodes.JsonNode?> documents;
        try
        {
            documents = Editing.YamlJson.ParseDocuments(manifest);
        }
        catch (Exception)
        {
            return [];
        }

        return documents
            .Select(d => d as System.Text.Json.Nodes.JsonObject)
            .Where(d => d is not null)
            .Select(d => new ManifestObject(
                d!["apiVersion"]?.GetValue<string>() ?? "",
                d["kind"]?.GetValue<string>() ?? "",
                d["metadata"]?["name"]?.GetValue<string>() ?? "",
                d["metadata"]?["namespace"]?.GetValue<string>()))
            .Where(o => o.Kind.Length > 0 && o.Name.Length > 0)
            .ToList();
    }

    /// <summary>The helm command that shows the same thing (for the kubectl/helm hint).</summary>
    public static string HelmCommand(string verb, HelmRelease release, string? extra = null) =>
        $"helm {verb} {release.Name} -n {release.Namespace}{(extra is null ? "" : " " + extra)}";

    private static async Task<(JsonElement? List, Exception? Error)> TryGetAsync(IKubeApi api, string path, CancellationToken cancellationToken)
    {
        try
        {
            return (await api.GetAsync(path, cancellationToken), null);
        }
        catch (KubeApiException e)
        {
            return (null, e);
        }
    }

    private static JsonElement? Prop(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(name, out var value) ? value : null;

    private static string? Str(JsonElement? element, string name) =>
        Prop(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static DateTimeOffset? Time(string? text) => DateTimeOffset.TryParse(text, out var t) ? t : null;
}
