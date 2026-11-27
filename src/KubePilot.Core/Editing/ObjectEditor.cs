using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using KubePilot.Api;
using KubePilot.Resources;

namespace KubePilot.Editing;

/// <summary>What saving an edit would do: the patch to send, plus anything ignored or wrong.</summary>
/// <param name="Operations">The JSON Patch (starting with a resourceVersion test) or empty when nothing changed.</param>
/// <param name="Warnings">Edits that were left out (read-only fields, status).</param>
/// <param name="Error">Why the edit can't be saved (YAML errors, identity changes); null when it can.</param>
public sealed record EditPlan(IReadOnlyList<JsonPatchOperation> Operations, IReadOnlyList<string> Warnings, string? Error)
{
    public bool HasChanges => Error is null && Operations.Any(o => o.Op != JsonPatchOperation.Test);

    /// <summary>The changes alone (without the concurrency test), for showing the user.</summary>
    public IEnumerable<JsonPatchOperation> Changes => Operations.Where(o => o.Op != JsonPatchOperation.Test);
}

/// <param name="Conflict">The object changed in the cluster since editing started.</param>
public sealed record EditResult(bool Success, string Message, KubeObject? Updated = null, bool Conflict = false);

/// <summary>
/// Edits existing objects the way <c>kubectl edit</c> does: diff the YAML the user started from against what
/// they saved, and send only the differences as a JSON Patch, guarded by a test on metadata.resourceVersion so
/// a change someone else made in the meantime is never silently overwritten. Unlike server-side apply of the
/// whole object, this doesn't take ownership of fields the user didn't touch.
/// </summary>
public static class ObjectEditor
{
    // fields the API server sets; edits to them are meaningless or rejected
    private static readonly string[] ReadOnlyPaths =
    [
        "/metadata/resourceVersion", "/metadata/uid", "/metadata/creationTimestamp", "/metadata/generation",
        "/metadata/selfLink", "/metadata/managedFields", "/metadata/deletionTimestamp", "/metadata/deletionGracePeriodSeconds"
    ];

    /// <summary>The YAML the user edits (what the YAML tab shows: no managedFields, kind/apiVersion first).</summary>
    public static string EditableYaml(KubeObject item) => item.ToYaml();

    /// <summary>The JSON equivalent of <see cref="EditableYaml"/>, the base the edit is compared against.</summary>
    public static JsonNode EditableJson(KubeObject item)
    {
        var node = JsonNode.Parse(item.Json.GetRawText())!.AsObject();
        if (item.ApiVersion is not null) node["apiVersion"] = item.ApiVersion;
        if (item.Kind is not null) node["kind"] = item.Kind;
        (node["metadata"] as JsonObject)?.Remove("managedFields");
        return node;
    }

    public static EditPlan Plan(KubeObject original, string editedYaml)
    {
        JsonNode? edited;
        try
        {
            edited = YamlJson.ParseSingle(editedYaml);
        }
        catch (YamlParseException e)
        {
            return new EditPlan([], [], e.Message);
        }

        if (edited is not JsonObject editedObject)
        {
            return new EditPlan([], [], "The YAML must be a single object (a mapping), not a list or a value.");
        }

        var identityError = CheckIdentity(original, editedObject);
        if (identityError is not null)
        {
            return new EditPlan([], [], identityError);
        }

        var warnings = new List<string>();
        var operations = JsonPatch.Diff(EditableJson(original), editedObject);

        var ignoredReadOnly = operations.Where(o => IsUnder(o.Path, ReadOnlyPaths)).ToList();
        if (ignoredReadOnly.Count > 0)
        {
            warnings.Add($"Ignored changes to fields the server manages: {string.Join(", ", ignoredReadOnly.Select(o => o.Path).Distinct())}.");
        }

        var ignoredStatus = operations.Where(o => IsUnder(o.Path, ["/status"])).ToList();
        if (ignoredStatus.Count > 0)
        {
            warnings.Add("Ignored changes to status; it's reported by the controllers, not set by editing.");
        }

        var changes = operations.Except(ignoredReadOnly).Except(ignoredStatus).ToList();
        if (changes.Count == 0)
        {
            return new EditPlan([], warnings, null);
        }

        List<JsonPatchOperation> patch = [];
        if (original.ResourceVersion is { } resourceVersion)
        {
            patch.Add(new JsonPatchOperation(JsonPatchOperation.Test, "/metadata/resourceVersion", JsonValue.Create(resourceVersion)));
        }

        patch.AddRange(changes);
        return new EditPlan(patch, warnings, null);
    }

    public static async Task<EditResult> ApplyAsync(IKubeApi api, ResourceType type, KubeObject original, EditPlan plan,
        bool dryRun, CancellationToken cancellationToken = default)
    {
        if (plan.Error is not null)
        {
            return new EditResult(false, plan.Error);
        }

        if (!plan.HasChanges)
        {
            return new EditResult(true, "No changes to save.", original);
        }

        // Strict: reject unknown or misspelt fields instead of the server silently dropping them (as kubectl does)
        var path = type.ObjectPath(original.Namespace, original.Name) +
                   $"?fieldManager={YamlApplier.FieldManager}&fieldValidation=Strict" + (dryRun ? "&dryRun=All" : "");
        try
        {
            var response = await api.PatchAsync(path, PatchTypes.JsonPatch, JsonPatch.Serialize(plan.Operations), cancellationToken);
            var updated = new KubeObject(response, type.Kind, type.GroupVersion);
            return new EditResult(true, dryRun ? "Dry run passed: the server accepted the change (nothing was saved)." : "Saved.", updated);
        }
        catch (KubeApiException e)
        {
            var conflict = e.StatusCode == HttpStatusCode.Conflict ||
                           (e.StatusCode == HttpStatusCode.UnprocessableEntity && await HasChangedSinceAsync(api, path, original, cancellationToken));
            return conflict
                ? new EditResult(false, ConflictMessage, Conflict: true)
                : new EditResult(false, KubeApiMessages.Simplify(e.Message));
        }
    }

    public const string ConflictMessage =
        "The object was changed in the cluster after you started editing, so nothing was saved. " +
        "Reload it to see the latest version, then make your change again.";

    // A failed JSON Patch "test" (our resourceVersion guard) comes back as a generic 422 "Invalid", the same as a
    // patch that no longer fits the object. Re-reading tells the two apart: if the version moved on, it's a conflict.
    private static async Task<bool> HasChangedSinceAsync(IKubeApi api, string path, KubeObject original, CancellationToken cancellationToken)
    {
        try
        {
            var queryStart = path.IndexOf('?');
            var current = new KubeObject(await api.GetAsync(queryStart < 0 ? path : path[..queryStart], cancellationToken));
            return current.ResourceVersion != original.ResourceVersion;
        }
        catch (KubeApiException)
        {
            return false; // e.g. deleted meanwhile: report the server's own error instead
        }
    }

    private static string? CheckIdentity(KubeObject original, JsonObject edited)
    {
        var apiVersion = edited["apiVersion"]?.GetValueKind() == JsonValueKind.String ? edited["apiVersion"]!.GetValue<string>() : null;
        var kind = edited["kind"]?.GetValueKind() == JsonValueKind.String ? edited["kind"]!.GetValue<string>() : null;
        var metadata = edited["metadata"] as JsonObject;
        var name = metadata?["name"]?.GetValueKind() == JsonValueKind.String ? metadata["name"]!.GetValue<string>() : null;
        var ns = metadata?["namespace"]?.GetValueKind() == JsonValueKind.String ? metadata["namespace"]!.GetValue<string>() : null;

        var changed = new List<string>();
        if (apiVersion != original.ApiVersion) changed.Add("apiVersion");
        if (kind != original.Kind) changed.Add("kind");
        if (name != original.Name) changed.Add("metadata.name");
        if ((ns ?? original.Namespace) != original.Namespace) changed.Add("metadata.namespace");

        return changed.Count == 0
            ? null
            : $"You can't change {string.Join(", ", changed)} of an existing object. To create a copy, use Apply YAML instead.";
    }

    private static bool IsUnder(string path, IEnumerable<string> prefixes) =>
        prefixes.Any(p => path == p || path.StartsWith(p + "/", StringComparison.Ordinal));
}
