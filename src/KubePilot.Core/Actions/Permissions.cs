using System.Collections.Concurrent;
using System.Text.Json;
using KubePilot.Api;

namespace KubePilot.Actions;

/// <summary>Something the user must be allowed to do: kubectl auth can-i VERB RESOURCE[/SUBRESOURCE] [NAME] [-n NS].</summary>
/// <param name="Namespace">Null for cluster-scoped resources, or "every namespace".</param>
/// <param name="Name">The object, when the permission can be granted per object (null: any).</param>
public sealed record Permission(string Verb, string Group, string Resource, string? Subresource = null, string? Namespace = null, string? Name = null)
{
    /// <summary>"patch deployments/scale" (with the group when it isn't core: "create jobs.batch").</summary>
    public string Label => $"{Verb} {Resource}{(Group.Length > 0 ? "." + Group : "")}{(Subresource is null ? "" : "/" + Subresource)}";

    /// <summary>The same check with kubectl.</summary>
    public string Kubectl => $"kubectl auth can-i {Label}{(Name is null ? "" : " " + Name)}{(Namespace is null ? "" : " -n " + Namespace)}";
}

/// <summary>Whether something's allowed; Allowed is null when the check itself couldn't be made (then don't block).</summary>
public sealed record PermissionResult(bool? Allowed, Permission? Denied = null)
{
    public static readonly PermissionResult Unknown = new(Allowed: null); // named: new(null) would pick the record's copy constructor
}

/// <summary>
/// Asks the API server what the user may do (SelfSubjectAccessReview, as kubectl auth can-i does), caching answers
/// for a minute so moving between objects doesn't repeat the same questions.
/// </summary>
public sealed class PermissionChecker
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<(string Context, Permission Permission), (DateTimeOffset At, bool? Allowed)> _cache = new();

    /// <summary>All of <paramref name="needed"/> allowed? The first denied one is reported.</summary>
    public async Task<PermissionResult> CheckAsync(string context, IKubeApi api, IReadOnlyList<Permission> needed, CancellationToken cancellationToken = default)
    {
        var results = await Task.WhenAll(needed.Select(async p => (Permission: p, Allowed: await CanAsync(context, api, p, cancellationToken))));
        if (results.FirstOrDefault(r => r.Allowed == false) is { Permission: not null } denied)
        {
            return new PermissionResult(false, denied.Permission);
        }

        return results.Any(r => r.Allowed is null) ? PermissionResult.Unknown : new PermissionResult(true);
    }

    /// <summary>One permission; null when the review couldn't be made (e.g. an old or unusual server).</summary>
    public async Task<bool?> CanAsync(string context, IKubeApi api, Permission permission, CancellationToken cancellationToken = default)
    {
        var key = (context, permission);
        if (_cache.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.At < CacheFor)
        {
            return cached.Allowed;
        }

        bool? allowed;
        try
        {
            var review = await api.PostAsync("/apis/authorization.k8s.io/v1/selfsubjectaccessreviews", Body(permission), cancellationToken);
            allowed = review.TryGetProperty("status", out var status) && status.TryGetProperty("allowed", out var a) && a.ValueKind == JsonValueKind.True;
        }
        catch (Exception e) when (e is KubeApiException or HttpRequestException or JsonException)
        {
            allowed = null;
        }

        _cache[key] = (DateTimeOffset.UtcNow, allowed);
        return allowed;
    }

    public static string Body(Permission p)
    {
        var attributes = new Dictionary<string, string>
        {
            ["verb"] = p.Verb,
            ["group"] = p.Group,
            ["resource"] = p.Resource
        };
        if (p.Subresource is not null) attributes["subresource"] = p.Subresource;
        if (p.Namespace is not null) attributes["namespace"] = p.Namespace;
        if (p.Name is not null) attributes["name"] = p.Name;

        return JsonSerializer.Serialize(new
        {
            apiVersion = "authorization.k8s.io/v1",
            kind = "SelfSubjectAccessReview",
            spec = new { resourceAttributes = attributes }
        });
    }
}
