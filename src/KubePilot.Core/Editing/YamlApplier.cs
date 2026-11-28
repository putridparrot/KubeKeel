using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using KubePilot.Api;
using KubePilot.Resources;

namespace KubePilot.Editing;

public enum ApplyOutcome
{
    Created,
    Configured,
    Unchanged,

    /// <summary>A dry run that the server accepted.</summary>
    Valid,
    Failed
}

/// <param name="Document">1-based position of the object in the YAML (List items count individually).</param>
public sealed record ApplyItemResult(
    int Document,
    string? Kind,
    string? Name,
    string? Namespace,
    ApplyOutcome Outcome,
    string Message,
    ResourceType? Type = null,
    KubeObject? Result = null)
{
    public bool Success => Outcome != ApplyOutcome.Failed;
}

/// <summary>
/// Applies YAML (any number of documents, including kind: List) with server-side apply, like
/// <c>kubectl apply --server-side</c>. Each object is applied in order; one failing doesn't stop the rest.
/// </summary>
public static class YamlApplier
{
    public const string FieldManager = AppIdentity.FieldManager;

    /// <param name="discover">Gets discovery; called with true to refresh when a kind is unknown (e.g. a CRD applied earlier in the same YAML).</param>
    /// <param name="defaultNamespace">For namespaced objects without metadata.namespace (falls back to "default").</param>
    /// <param name="force">Take ownership of fields other managers own (kubectl --force-conflicts).</param>
    /// <exception cref="YamlParseException">The YAML is invalid; nothing was applied.</exception>
    public static async Task<IReadOnlyList<ApplyItemResult>> ApplyAsync(
        IKubeApi api,
        Func<bool, Task<DiscoveryResult>> discover,
        string yaml,
        string? defaultNamespace,
        bool dryRun,
        bool force,
        CancellationToken cancellationToken = default)
    {
        var objects = Flatten(YamlJson.ParseDocuments(yaml)).ToList();
        var results = new List<ApplyItemResult>();
        var discovery = await discover(false);
        var refreshed = false;

        for (var i = 0; i < objects.Count; i++)
        {
            var document = i + 1;
            if (objects[i] is not JsonObject item)
            {
                results.Add(new ApplyItemResult(document, null, null, null, ApplyOutcome.Failed, "Not an object (expected apiVersion, kind and metadata)."));
                continue;
            }

            var apiVersion = Text(item, "apiVersion");
            var kind = Text(item, "kind");
            var metadata = item["metadata"] as JsonObject;
            var name = metadata is null ? null : Text(metadata, "name");

            if (apiVersion is null || kind is null)
            {
                results.Add(new ApplyItemResult(document, kind, name, null, ApplyOutcome.Failed, "Missing apiVersion or kind."));
                continue;
            }

            if (metadata is null || name is null)
            {
                results.Add(new ApplyItemResult(document, kind, name, null, ApplyOutcome.Failed,
                    metadata?["generateName"] is not null
                        ? "Apply needs metadata.name; generateName is only supported when creating with kubectl create."
                        : "Missing metadata.name."));
                continue;
            }

            var type = discovery.FindKind(apiVersion, kind);
            if (type is null && !refreshed)
            {
                discovery = await discover(true); // perhaps its CRD was applied a moment ago
                refreshed = true;
                type = discovery.FindKind(apiVersion, kind);
            }

            if (type is null)
            {
                results.Add(new ApplyItemResult(document, kind, name, null, ApplyOutcome.Failed,
                    $"The cluster doesn't serve {kind} in {apiVersion}. Is its CRD installed (and established)?"));
                continue;
            }

            string? ns = null;
            if (type.Namespaced)
            {
                ns = Text(metadata, "namespace") ?? (string.IsNullOrEmpty(defaultNamespace) ? "default" : defaultNamespace);
                metadata["namespace"] = ns;
            }
            else
            {
                metadata.Remove("namespace"); // meaningless for cluster-scoped objects
            }

            results.Add(await ApplyOneAsync(api, type, item, document, kind, name, ns, dryRun, force, cancellationToken));
        }

        return results;
    }

    private static async Task<ApplyItemResult> ApplyOneAsync(IKubeApi api, ResourceType type, JsonObject item, int document,
        string kind, string name, string? ns, bool dryRun, bool force, CancellationToken cancellationToken)
    {
        var objectPath = type.ObjectPath(ns, name);

        // look first, so we can say created / configured / unchanged like kubectl
        string? before = null;
        try
        {
            var existing = await api.GetAsync(objectPath, cancellationToken);
            before = new KubeObject(existing).ResourceVersion;
        }
        catch (KubeApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // will be created
        }
        catch (KubeApiException)
        {
            // e.g. not allowed to get but allowed to patch; carry on and let the apply decide
        }

        // Strict: reject unknown or misspelt fields instead of the server silently dropping them (as kubectl does)
        var query = $"?fieldManager={FieldManager}&fieldValidation=Strict" + (force ? "&force=true" : "") + (dryRun ? "&dryRun=All" : "");
        try
        {
            // JSON is valid YAML, and the apply content type accepts both
            var response = await api.PatchAsync(objectPath + query, PatchTypes.Apply, item.ToJsonString(), cancellationToken);
            var result = new KubeObject(response, type.Kind, type.GroupVersion);

            var (outcome, message) = dryRun
                ? (ApplyOutcome.Valid, before is null ? "would be created (dry run)" : "would be configured (dry run)")
                : before is null
                    ? (ApplyOutcome.Created, "created")
                    : before == result.ResourceVersion
                        ? (ApplyOutcome.Unchanged, "unchanged")
                        : (ApplyOutcome.Configured, "configured");

            return new ApplyItemResult(document, kind, name, ns, outcome, message, type, result);
        }
        catch (KubeApiException e) when (e.StatusCode == HttpStatusCode.Conflict && !force)
        {
            return new ApplyItemResult(document, kind, name, ns, ApplyOutcome.Failed,
                $"{KubeApiMessages.Simplify(e.Message)} (another manager owns these fields; turn on \"Force conflicts\" to take them over)", type);
        }
        catch (KubeApiException e)
        {
            return new ApplyItemResult(document, kind, name, ns, ApplyOutcome.Failed, KubeApiMessages.Simplify(e.Message), type);
        }
    }

    // kind: List (as produced by kubectl get -o yaml) holds the real objects in items
    private static IEnumerable<JsonNode?> Flatten(IEnumerable<JsonNode?> documents)
    {
        foreach (var document in documents)
        {
            if (document is JsonObject list && Text(list, "kind") is { } kind && kind.EndsWith("List", StringComparison.Ordinal) &&
                list["items"] is JsonArray items)
            {
                foreach (var item in items)
                {
                    yield return item;
                }
            }
            else
            {
                yield return document;
            }
        }
    }

    private static string? Text(JsonObject node, string property) =>
        node[property] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}
