using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using k8s;
using k8s.Models;
using KubeKeel.Api;
using KubeKeel.Clusters;
using KubeKeel.Services;
using PutridParrot.Results;

namespace KubeKeel.UI.Tests;

public sealed record SentPatch(string Path, string ContentType, string Body);

/// <summary>An API that answers GETs from a function and records what's sent.</summary>
public sealed class RecordingApi : IKubeApi
{
    public Func<string, JsonElement> OnGet { get; set; } = path => throw new KubeApiException(System.Net.HttpStatusCode.NotFound, $"no {path}");

    public ConcurrentQueue<string> Gets { get; } = new();
    public ConcurrentQueue<SentPatch> Patches { get; } = new();

    public static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public Task<JsonElement> GetAsync(string pathAndQuery, CancellationToken cancellationToken = default)
    {
        Gets.Enqueue(pathAndQuery);
        return Task.FromResult(OnGet(pathAndQuery));
    }

    public Task<JsonElement> PatchAsync(string pathAndQuery, string contentType, string body, CancellationToken cancellationToken = default)
    {
        Patches.Enqueue(new SentPatch(pathAndQuery, contentType, body));
        return Task.FromResult(Json("{}"));
    }

    public Task<JsonElement> PostAsync(string pathAndQuery, string body, CancellationToken cancellationToken = default) => Task.FromResult(Json("{}"));

    public Task<JsonElement> DeleteAsync(string pathAndQuery, string? body = null, CancellationToken cancellationToken = default) => Task.FromResult(Json("{}"));

#pragma warning disable CS1998 // nothing streams in these tests
    public async IAsyncEnumerable<WatchEvent> WatchAsync(string pathAndQuery, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield break;
    }

    /// <summary>The lines a stream (a pod's log) gives; none unless a test says.</summary>
    public Func<string, IEnumerable<string>> OnStream { get; set; } = _ => [];

    public async IAsyncEnumerable<string> StreamLinesAsync(string pathAndQuery, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var line in OnStream(pathAndQuery))
        {
            yield return line;
        }
    }
#pragma warning restore CS1998
}

/// <summary>One context, whose API is the one given.</summary>
public sealed class FakeClusterManager(IKubeApi api, string context = "test") : IClusterManager
{
    private sealed class Connection(KubeContext context, IKubeApi api) : IClusterConnection
    {
        public KubeContext Context { get; } = context;
        public KubernetesClientConfiguration Configuration => throw new NotSupportedException();
        public IKubernetes Client => throw new NotSupportedException();
        public IKubeApi Api { get; } = api;
    }

    private readonly Connection _connection = new(new KubeContext(context, "c", "https://k", "u", null, null), api);

    public IReadOnlyList<string> KubeConfigPaths => [];
    public IReadOnlyList<string> UserKubeConfigPaths => [];
    public string? KubeConfigFolder => null;
    public bool IsInKubeConfigFolder(KubeContext context) => false;
    public IReadOnlyList<string> WatchedFolders => [];
    public string? WatchedFolderOf(KubeContext context) => null;
    public CloudSignIn SignInKind(string contextName) => CloudSignIn.None;
    public IReadOnlyDictionary<string, string> SignInEnvironment(string contextName) => new Dictionary<string, string>();
    public KubeConfigLoadResult LastLoad => throw new NotSupportedException();
    public IReadOnlyList<KubeContext> Contexts => [_connection.Context];
    public string? CurrentContextName => context;
    public IReadOnlyCollection<IClusterConnection> Connections => [_connection];

    public event EventHandler? ContextsChanged { add { } remove { } }

    public void Reload() { }
    public IClusterConnection GetConnection(string contextName) => _connection;

    public bool TryGetConnection(string contextName, out IClusterConnection? connection)
    {
        connection = _connection;
        return true;
    }

    public bool Disconnect(string contextName) => false;
}

/// <summary>The "current" context and namespace, and nothing else.</summary>
public sealed class FakeClientService(string context = "test") : IKubernetesClientService
{
    public void UseContext(string contextName, string? ns = null) { }
    public string GetCurrentContext() => context;

    public event EventHandler? ContextChanged { add { } remove { } }
    public event EventHandler? NamespaceChanged { add { } remove { } }

    public void SetNamespace(string? ns = null) { }
    public string GetCurrentNamespace() => "";
    public string GetNamespaceFor(string contextName) => "";
    public void SetNamespaceFor(string contextName, string? ns) { }
    public Task<string[]> GetNamespaceNamesAsync() => Task.FromResult(Array.Empty<string>());
    public Task<IResult<V1NamespaceList>> GetNamespacesAsync(string? contextName = null) => throw new NotSupportedException();
}
