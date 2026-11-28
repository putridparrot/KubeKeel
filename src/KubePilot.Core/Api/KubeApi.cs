using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using k8s;

namespace KubePilot.Api;

/// <summary>
/// <see cref="IKubeApi"/> over a configured <see cref="Kubernetes"/> client, reusing its HttpClient
/// (TLS/client certificates) and credentials (tokens, exec plugins).
/// </summary>
public sealed class KubeApi(Kubernetes client) : IKubeApi
{
    // Non-watch requests get a timeout; watches are bounded by the server-side timeoutSeconds instead.
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    public Task<JsonElement> GetAsync(string pathAndQuery, CancellationToken cancellationToken = default) =>
        GetJsonAsync(pathAndQuery, "application/json", cancellationToken);

    // asks for PartialObjectMetadataList (falling back to the full list on servers that can't)
    public Task<JsonElement> GetMetadataListAsync(string pathAndQuery, CancellationToken cancellationToken = default) =>
        GetJsonAsync(pathAndQuery, "application/json;as=PartialObjectMetadataList;g=meta.k8s.io;v=v1, application/json", cancellationToken);

    private async Task<JsonElement> GetJsonAsync(string pathAndQuery, string accept, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        using var response = await SendAsync(pathAndQuery, timeout.Token, accept: accept);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
        return document.RootElement.Clone();
    }

    public async IAsyncEnumerable<WatchEvent> WatchAsync(string pathAndQuery,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(pathAndQuery, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var type = root.GetProperty("type").GetString() ?? string.Empty;
            yield return new WatchEvent(type, root.GetProperty("object").Clone());
        }
    }

    public async IAsyncEnumerable<string> StreamLinesAsync(string pathAndQuery,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(pathAndQuery, cancellationToken, accept: "*/*");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            yield return line;
        }
    }

    public Task<JsonElement> PatchAsync(string pathAndQuery, string contentType, string body,
        CancellationToken cancellationToken = default) =>
        SendJsonAsync(HttpMethod.Patch, pathAndQuery, contentType, body, cancellationToken);

    public Task<JsonElement> PostAsync(string pathAndQuery, string body, CancellationToken cancellationToken = default) =>
        SendJsonAsync(HttpMethod.Post, pathAndQuery, "application/json", body, cancellationToken);

    public Task<JsonElement> DeleteAsync(string pathAndQuery, string? body = null, CancellationToken cancellationToken = default) =>
        SendJsonAsync(HttpMethod.Delete, pathAndQuery, "application/json", body, cancellationToken);

    private async Task<JsonElement> SendJsonAsync(HttpMethod method, string pathAndQuery, string contentType, string? body,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);

        HttpContent? content = null;
        if (body is not null)
        {
            content = new StringContent(body, System.Text.Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }

        using var response = await SendAsync(pathAndQuery, timeout.Token, method: method, content: content);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        if (response.Content.Headers.ContentLength == 0)
        {
            return default;
        }

        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
        return document.RootElement.Clone();
    }

    private async Task<HttpResponseMessage> SendAsync(string pathAndQuery, CancellationToken cancellationToken,
        string accept = "application/json", HttpMethod? method = null, HttpContent? content = null)
    {
        // Append rather than resolve, so a BaseUri with a path prefix (e.g. a Rancher proxy) is kept.
        var uri = new Uri(client.BaseUri.ToString().TrimEnd('/') + pathAndQuery);
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("Accept", accept); // may carry parameters and alternatives
        request.Content = content;

        if (client.Credentials is { } credentials)
        {
            await credentials.ProcessHttpRequestAsync(request, cancellationToken);
        }

        var response = await client.HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw ToException(response.StatusCode, body);
        }
    }

    private static KubeApiException ToException(HttpStatusCode statusCode, string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return KubeApiException.FromStatus(document.RootElement, statusCode);
            }
        }
        catch (JsonException)
        {
            // not a Status object
        }

        var text = string.IsNullOrWhiteSpace(body) ? statusCode.ToString() : body.Trim();
        return new KubeApiException(statusCode, $"{(int)statusCode} {text}");
    }
}
