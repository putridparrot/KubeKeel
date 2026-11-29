using System.Runtime.CompilerServices;
using System.Text.Json;
using k8s.KubeConfigModels;
using KubeKeel.Api;

namespace KubeKeel.Clusters;

/// <summary>
/// For a context that signs in through a credential plugin: when getting a token fails (an expired cloud login,
/// say), the request fails with a 401 that says why and what to do (<see cref="CredentialPlugins"/>), instead of the
/// client's "failed deserialization". Watchers retry a 401, so signing in again (az login) brings the views back.
/// </summary>
public sealed class SignInExplainingKubeApi(string context, IKubeApi inner, ExternalExecution exec) : IKubeApi
{
    public Task<JsonElement> GetAsync(string pathAndQuery, CancellationToken cancellationToken = default) =>
        Explained(() => inner.GetAsync(pathAndQuery, cancellationToken), cancellationToken);

    public Task<JsonElement> GetMetadataListAsync(string pathAndQuery, CancellationToken cancellationToken = default) =>
        Explained(() => inner.GetMetadataListAsync(pathAndQuery, cancellationToken), cancellationToken);

    public Task<JsonElement> PatchAsync(string pathAndQuery, string contentType, string body, CancellationToken cancellationToken = default) =>
        Explained(() => inner.PatchAsync(pathAndQuery, contentType, body, cancellationToken), cancellationToken);

    public Task<JsonElement> PostAsync(string pathAndQuery, string body, CancellationToken cancellationToken = default) =>
        Explained(() => inner.PostAsync(pathAndQuery, body, cancellationToken), cancellationToken);

    public Task<JsonElement> DeleteAsync(string pathAndQuery, string? body = null, CancellationToken cancellationToken = default) =>
        Explained(() => inner.DeleteAsync(pathAndQuery, body, cancellationToken), cancellationToken);

    public IAsyncEnumerable<WatchEvent> WatchAsync(string pathAndQuery, CancellationToken cancellationToken = default) =>
        ExplainedStream(inner.WatchAsync(pathAndQuery, cancellationToken), cancellationToken);

    public IAsyncEnumerable<string> StreamLinesAsync(string pathAndQuery, CancellationToken cancellationToken = default) =>
        ExplainedStream(inner.StreamLinesAsync(pathAndQuery, cancellationToken), cancellationToken);

    private async Task<T> Explained<T>(Func<Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call();
        }
        catch (Exception e) when (CredentialPlugins.IsPluginFailure(e))
        {
            throw await CredentialPlugins.ExplainAsync(context, exec, e, cancellationToken);
        }
    }

    // (a yield can't sit inside a try with a catch: step the enumerator by hand)
    private async IAsyncEnumerable<T> ExplainedStream<T>(IAsyncEnumerable<T> stream, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var items = stream.GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            T item;
            try
            {
                if (!await items.MoveNextAsync())
                {
                    yield break;
                }

                item = items.Current;
            }
            catch (Exception e) when (CredentialPlugins.IsPluginFailure(e))
            {
                throw await CredentialPlugins.ExplainAsync(context, exec, e, cancellationToken);
            }

            yield return item;
        }
    }
}
