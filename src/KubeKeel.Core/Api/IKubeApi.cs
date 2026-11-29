using System.Net;
using System.Text.Json;

namespace KubeKeel.Api;

/// <summary>
/// Minimal raw access to the Kubernetes REST API: GET a JSON document, or stream a watch.
/// Works the same for core, built-in groups and CRDs, which the typed client can't do generically.
/// </summary>
public interface IKubeApi
{
    /// <summary>GETs <paramref name="pathAndQuery"/> (e.g. <c>/api/v1/pods?limit=500</c>) and returns the JSON body.</summary>
    /// <exception cref="KubeApiException">The server returned a non-success status.</exception>
    Task<JsonElement> GetAsync(string pathAndQuery, CancellationToken cancellationToken = default);

    /// <summary>
    /// GETs a list with only each item's metadata (a PartialObjectMetadataList): cheap for searching by name, and
    /// doesn't download e.g. Secret data. Implementations without that support return the full list.
    /// </summary>
    Task<JsonElement> GetMetadataListAsync(string pathAndQuery, CancellationToken cancellationToken = default) =>
        GetAsync(pathAndQuery, cancellationToken);

    /// <summary>
    /// Opens a watch (the caller adds <c>watch=true</c> etc. to the query) and yields each event until
    /// the server closes the stream.
    /// </summary>
    /// <exception cref="KubeApiException">The server returned a non-success status (e.g. 410 Gone).</exception>
    IAsyncEnumerable<WatchEvent> WatchAsync(string pathAndQuery, CancellationToken cancellationToken = default);

    /// <summary>
    /// GETs a plain-text endpoint (e.g. <c>pods/{name}/log?follow=true</c>) and yields it line by line
    /// until the server closes the stream.
    /// </summary>
    /// <exception cref="KubeApiException">The server returned a non-success status.</exception>
    IAsyncEnumerable<string> StreamLinesAsync(string pathAndQuery, CancellationToken cancellationToken = default);

    /// <summary>PATCHes a resource and returns the server's resulting object.</summary>
    /// <param name="contentType">
    /// The patch type: <see cref="PatchTypes.JsonPatch"/>, <see cref="PatchTypes.MergePatch"/> or <see cref="PatchTypes.Apply"/>.
    /// </param>
    /// <exception cref="KubeApiException">The server rejected the patch (validation, conflict, precondition...).</exception>
    Task<JsonElement> PatchAsync(string pathAndQuery, string contentType, string body, CancellationToken cancellationToken = default);

    /// <summary>POSTs a JSON body (create an object, or a subresource such as pods/eviction) and returns the result.</summary>
    /// <exception cref="KubeApiException">The server rejected the request.</exception>
    Task<JsonElement> PostAsync(string pathAndQuery, string body, CancellationToken cancellationToken = default);

    /// <summary>DELETEs an object, optionally with a DeleteOptions body, and returns the server's response.</summary>
    /// <exception cref="KubeApiException">The server rejected the request.</exception>
    Task<JsonElement> DeleteAsync(string pathAndQuery, string? body = null, CancellationToken cancellationToken = default);
}

public static class PatchTypes
{
    /// <summary>RFC 6902 JSON Patch: a list of operations (used for edits of existing objects).</summary>
    public const string JsonPatch = "application/json-patch+json";

    /// <summary>RFC 7386 JSON Merge Patch.</summary>
    public const string MergePatch = "application/merge-patch+json";

    /// <summary>Strategic merge patch (built-in kinds only): lists such as containers merge by name instead of being replaced.</summary>
    public const string StrategicMerge = "application/strategic-merge-patch+json";

    /// <summary>Server-side apply (kubectl apply --server-side). The body is YAML or JSON.</summary>
    public const string Apply = "application/apply-patch+yaml";
}

/// <summary>One line of a watch stream.</summary>
/// <param name="Type">ADDED, MODIFIED, DELETED, BOOKMARK or ERROR.</param>
/// <param name="Object">The object (a Status object for ERROR).</param>
public sealed record WatchEvent(string Type, JsonElement Object)
{
    public const string Added = "ADDED";
    public const string Modified = "MODIFIED";
    public const string Deleted = "DELETED";
    public const string Bookmark = "BOOKMARK";
    public const string Error = "ERROR";
}

public sealed class KubeApiException(HttpStatusCode statusCode, string message, string? reason = null)
    : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;

    /// <summary>The Status object's machine-readable reason (e.g. "Expired", "NotFound"), if any.</summary>
    public string? Reason { get; } = reason;

    public bool IsGone => StatusCode == HttpStatusCode.Gone;

    /// <summary>Not allowed (403), or not authenticated (401): retrying won't help until something changes.</summary>
    public bool IsDenied => StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized;

    /// <summary>Builds an exception from a Kubernetes Status object (as returned in error bodies and watch ERROR events).</summary>
    public static KubeApiException FromStatus(JsonElement status, HttpStatusCode? fallbackCode = null)
    {
        var code = status.TryGetProperty("code", out var c) && c.TryGetInt32(out var value)
            ? (HttpStatusCode)value
            : fallbackCode ?? HttpStatusCode.InternalServerError;
        var message = status.TryGetProperty("message", out var m) ? m.GetString() : null;
        var reason = status.TryGetProperty("reason", out var r) ? r.GetString() : null;
        return new KubeApiException(code, message ?? $"Kubernetes API error {(int)code}", reason);
    }
}
