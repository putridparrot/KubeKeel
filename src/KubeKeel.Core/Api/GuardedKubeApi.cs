using System.Text.Json;
using System.Text.Json.Nodes;
using KubeKeel.Changes;
using KubeKeel.Clusters;

namespace KubeKeel.Api;

/// <summary>
/// Every change KubeKeel makes to a cluster goes through here: refused when the context is protected (and not
/// unlocked), and recorded in the change log otherwise, with the object as it was just before and, for a merge
/// patch, how to undo it. Reads, streams and dry runs pass straight through.
/// </summary>
public sealed class GuardedKubeApi(string context, IKubeApi inner, ChangeGuard guard, ChangeLog log) : IKubeApi
{
    public IKubeApi Inner => inner;

    public Task<JsonElement> GetAsync(string pathAndQuery, CancellationToken cancellationToken = default) =>
        inner.GetAsync(pathAndQuery, cancellationToken);

    public Task<JsonElement> GetMetadataListAsync(string pathAndQuery, CancellationToken cancellationToken = default) =>
        inner.GetMetadataListAsync(pathAndQuery, cancellationToken);

    public IAsyncEnumerable<WatchEvent> WatchAsync(string pathAndQuery, CancellationToken cancellationToken = default) =>
        inner.WatchAsync(pathAndQuery, cancellationToken);

    public IAsyncEnumerable<string> StreamLinesAsync(string pathAndQuery, CancellationToken cancellationToken = default) =>
        inner.StreamLinesAsync(pathAndQuery, cancellationToken);

    public async Task<JsonElement> PatchAsync(string pathAndQuery, string contentType, string body, CancellationToken cancellationToken = default)
    {
        if (IsDryRun(pathAndQuery))
        {
            return await inner.PatchAsync(pathAndQuery, contentType, body, cancellationToken);
        }

        guard.EnsureAllowed(context, "change objects");
        var before = await BeforeAsync(pathAndQuery, cancellationToken);
        var result = await inner.PatchAsync(pathAndQuery, contentType, body, cancellationToken);
        log.Record(context, "patch", pathAndQuery, contentType, body, Text(before), UndoFor(pathAndQuery, contentType, body, before));
        return result;
    }

    public async Task<JsonElement> PostAsync(string pathAndQuery, string body, CancellationToken cancellationToken = default)
    {
        if (IsDryRun(pathAndQuery))
        {
            return await inner.PostAsync(pathAndQuery, body, cancellationToken);
        }

        guard.EnsureAllowed(context, "create objects");
        var result = await inner.PostAsync(pathAndQuery, body, cancellationToken);
        log.Record(context, pathAndQuery.Contains("/eviction", StringComparison.Ordinal) ? "evict" : "create", pathAndQuery, "application/json", body, null, null);
        return result;
    }

    public async Task<JsonElement> DeleteAsync(string pathAndQuery, string? body = null, CancellationToken cancellationToken = default)
    {
        if (IsDryRun(pathAndQuery))
        {
            return await inner.DeleteAsync(pathAndQuery, body, cancellationToken);
        }

        guard.EnsureAllowed(context, "delete objects");
        var before = await BeforeAsync(pathAndQuery, cancellationToken);
        var result = await inner.DeleteAsync(pathAndQuery, body, cancellationToken);
        log.Record(context, "delete", pathAndQuery, null, body, Text(before), null);
        return result;
    }

    private static bool IsDryRun(string pathAndQuery) => pathAndQuery.Contains("dryRun=All", StringComparison.Ordinal);

    // the object as it was (best effort: not for Secrets, whose contents aren't logged; managedFields dropped)
    private async Task<JsonElement?> BeforeAsync(string pathAndQuery, CancellationToken cancellationToken)
    {
        var path = pathAndQuery.Split('?')[0];
        if (ChangeLog.IsSecret(path, null))
        {
            return null;
        }

        try
        {
            var json = JsonNode.Parse((await inner.GetAsync(path, cancellationToken)).GetRawText());
            (json?["metadata"] as JsonObject)?.Remove("managedFields");
            return json is null ? null : JsonDocument.Parse(json.ToJsonString()).RootElement.Clone();
        }
        catch (Exception e) when (e is KubeApiException or JsonException or HttpRequestException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement? json) => json?.GetRawText();

    /// <summary>
    /// The reverse of a strategic merge or merge patch, from the object as it was. Not for server-side apply or JSON
    /// patches (their effect depends on more than the body), nor subresources other than scale (an ephemeral
    /// container can't be removed).
    /// </summary>
    public static string? UndoFor(string pathAndQuery, string contentType, string body, JsonElement? before)
    {
        if (before is null || contentType is not (PatchTypes.StrategicMerge or PatchTypes.MergePatch))
        {
            return null;
        }

        var path = pathAndQuery.Split('?')[0];
        if (path.EndsWith("/status", StringComparison.Ordinal) || path.EndsWith("/ephemeralcontainers", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return Insights.InsightFixes.Reverse(before, JsonNode.Parse(body), contentType == PatchTypes.StrategicMerge)?.ToJsonString();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
