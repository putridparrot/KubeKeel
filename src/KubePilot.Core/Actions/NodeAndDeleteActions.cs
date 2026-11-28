using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using KubePilot.Api;
using KubePilot.Resources;

namespace KubePilot.Actions;

/// <summary>Mark a node (un)schedulable (kubectl cordon/uncordon).</summary>
public sealed class CordonAction(bool cordon) : ResourceAction
{
    public override string Id => cordon ? "cordon" : "uncordon";
    public override string Title => cordon ? "Cordon" : "Uncordon";

    public override bool AppliesTo(ResourceType type, KubeObject item) => Is(type, "", "Node") && IsCordoned(item) != cordon;

    public static bool IsCordoned(KubeObject node) => node.Get("spec", "unschedulable") is { ValueKind: JsonValueKind.True };

    public override string Describe(ResourceType type, KubeObject item, ActionInput input) => cordon
        ? $"Stop new pods being scheduled on {item.Name}. Pods already running there keep running."
        : $"Allow new pods to be scheduled on {item.Name} again.";

    public override string Kubectl(ResourceType type, KubeObject item, ActionInput input) => $"kubectl {(cordon ? "cordon" : "uncordon")} {item.Name}";

    public override async Task<ActionResult> ExecuteAsync(ActionContext context, ActionInput input, bool dryRun, CancellationToken cancellationToken = default)
    {
        await SetUnschedulableAsync(context, cordon, dryRun, cancellationToken);
        return new ActionResult(true, $"{(cordon ? "Cordoned" : "Uncordoned")} {context.Item.Name}{DryRunNote(dryRun)}.");
    }

    internal static Task SetUnschedulableAsync(ActionContext context, bool unschedulable, bool dryRun, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["spec"] = new JsonObject { ["unschedulable"] = unschedulable } }.ToJsonString();
        return context.Api.PatchAsync(ObjectPath(context) + Query(dryRun), PatchTypes.MergePatch, body, cancellationToken);
    }
}

/// <summary>
/// Cordon a node and evict its pods (kubectl drain). Like kubectl: DaemonSet and static (mirror) pods are left
/// alone; pods with emptyDir data or without a controller are skipped unless the matching option is set; and
/// evictions honour PodDisruptionBudgets (a blocked eviction is reported, not forced).
/// </summary>
public sealed class DrainAction : ResourceAction
{
    public override string Id => "drain";

    // cordons the node, then evicts its pods (in any namespace)
    public override IReadOnlyList<Permission> Requires(ResourceType type, KubeObject item) =>
        [new Permission("patch", "", "nodes", null, null, item.Name), new Permission("create", "", "pods", "eviction")];
    public override string Title => "Drain";
    public override bool IsDangerous => true;
    public override ActionInputs Inputs => ActionInputs.DrainOptions;

    public override bool AppliesTo(ResourceType type, KubeObject item) => Is(type, "", "Node");

    public override string Describe(ResourceType type, KubeObject item, ActionInput input) =>
        $"Cordon {item.Name}, then evict its pods so they're rescheduled elsewhere (DaemonSet and static pods stay). " +
        "Evictions respect PodDisruptionBudgets.";

    public override string Kubectl(ResourceType type, KubeObject item, ActionInput input) =>
        $"kubectl drain {item.Name} --ignore-daemonsets{(input.DeleteEmptyDirData ? " --delete-emptydir-data" : "")}{(input.Force ? " --force" : "")}";

    public override async Task<ActionResult> ExecuteAsync(ActionContext context, ActionInput input, bool dryRun, CancellationToken cancellationToken = default)
    {
        var node = context.Item.Name;
        await CordonAction.SetUnschedulableAsync(context, true, dryRun, cancellationToken);

        var list = await context.Api.GetAsync($"/api/v1/pods?fieldSelector={Uri.EscapeDataString($"spec.nodeName={node}")}", cancellationToken);
        var pods = list.TryGetProperty("items", out var items)
            ? items.EnumerateArray().Select(e => new KubeObject(e, "Pod", "v1")).OrderBy(p => p.Key).ToList()
            : [];

        var details = new List<string>();
        int evicted = 0, blocked = 0, skipped = 0, failed = 0;

        foreach (var pod in pods)
        {
            var reason = SkipReason(pod, input);
            if (reason is not null)
            {
                details.Add($"{pod.Key}: {reason}");
                skipped++;
                continue;
            }

            try
            {
                await EvictAsync(context.Api, pod, dryRun, cancellationToken);
                details.Add($"{pod.Key}: evicted{(dryRun ? " (dry run)" : "")}");
                evicted++;
            }
            catch (KubeApiException e) when (e.StatusCode == HttpStatusCode.TooManyRequests)
            {
                details.Add($"{pod.Key}: blocked by a PodDisruptionBudget; try again once other pods are ready");
                blocked++;
            }
            catch (KubeApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                details.Add($"{pod.Key}: already gone");
            }
            catch (KubeApiException e)
            {
                details.Add($"{pod.Key}: {KubeApiMessages.Simplify(e.Message)}");
                failed++;
            }
        }

        var summary = $"Cordoned {node} and evicted {evicted} pod{(evicted == 1 ? "" : "s")}" +
                      (blocked > 0 ? $"; {blocked} blocked by disruption budgets" : "") +
                      (skipped > 0 ? $"; {skipped} left in place" : "") +
                      (failed > 0 ? $"; {failed} failed" : "") + DryRunNote(dryRun) + ".";
        return new ActionResult(blocked == 0 && failed == 0, summary, details);
    }

    /// <summary>Why kubectl drain would leave this pod alone (or refuse), or null to evict it.</summary>
    public static string? SkipReason(KubeObject pod, ActionInput input)
    {
        if (pod.GetString("status", "phase") is "Succeeded" or "Failed")
        {
            return null; // finished pods are always removed
        }

        if (pod.Annotations.ContainsKey("kubernetes.io/config.mirror"))
        {
            return "static pod, managed by the kubelet (left in place)";
        }

        var owners = pod.GetArray("metadata", "ownerReferences").ToList();
        if (owners.Any(o => o.TryGetProperty("kind", out var kind) && kind.GetString() == "DaemonSet"))
        {
            return "DaemonSet pod (left in place; it would be recreated on this node)";
        }

        if (!input.DeleteEmptyDirData && pod.GetArray("spec", "volumes").Any(v => v.TryGetProperty("emptyDir", out _)))
        {
            return "uses emptyDir, whose data would be lost (turn on \"Delete emptyDir data\" to evict)";
        }

        if (!input.Force && !owners.Any(o => o.TryGetProperty("controller", out var c) && c.ValueKind == JsonValueKind.True))
        {
            return "not managed by a controller, so it wouldn't be recreated (turn on \"Force\" to evict)";
        }

        return null;
    }

    private static Task EvictAsync(IKubeApi api, KubeObject pod, bool dryRun, CancellationToken cancellationToken)
    {
        var ns = pod.Namespace ?? "default";
        var eviction = new JsonObject
        {
            ["apiVersion"] = "policy/v1",
            ["kind"] = "Eviction",
            ["metadata"] = new JsonObject { ["name"] = pod.Name, ["namespace"] = ns }
        }.ToJsonString();

        return api.PostAsync(
            $"/api/v1/namespaces/{Uri.EscapeDataString(ns)}/pods/{Uri.EscapeDataString(pod.Name)}/eviction{(dryRun ? "?dryRun=All" : "")}",
            eviction, cancellationToken);
    }
}

/// <summary>Delete an object (kubectl delete). Dependents are cleaned up in the background.</summary>
public sealed class DeleteAction : ResourceAction
{
    // deleting these takes a lot with it, so the user types the name to confirm
    private static readonly HashSet<(string Group, string Kind)> Weighty =
    [
        ("", "Namespace"),
        ("", "Node"),
        ("", "PersistentVolume"),
        ("", "PersistentVolumeClaim"),
        ("apiextensions.k8s.io", "CustomResourceDefinition")
    ];

    public override string Id => "delete";

    public override IReadOnlyList<Permission> Requires(ResourceType type, KubeObject item) =>
        [new Permission("delete", type.Group, type.Plural, null, type.Namespaced ? item.Namespace : null, item.Name)];
    public override string Title => "Delete";
    public override bool IsDangerous => true;

    public override bool AppliesTo(ResourceType type, KubeObject item) => type.Verbs.Contains("delete");

    public override bool RequiresTypedConfirmation(ResourceType type, KubeObject item) => Weighty.Contains((type.Group, type.Kind));

    public override string Describe(ResourceType type, KubeObject item, ActionInput input) => (type.Group, type.Kind) switch
    {
        ("", "Namespace") => $"Delete namespace {item.Name} and EVERYTHING in it. This can't be undone.",
        ("apiextensions.k8s.io", "CustomResourceDefinition") => $"Delete {item.Name} and ALL objects of that type in every namespace. This can't be undone.",
        ("", "PersistentVolume" or "PersistentVolumeClaim") => $"Delete {type.Kind} {item.Name}. Depending on its reclaim policy the stored data may be deleted too.",
        ("", "Pod") when item.GetArray("metadata", "ownerReferences").Any() => $"Delete pod {item.Name}. Its controller will create a replacement.",
        _ => $"Delete {type.Kind} {item.Name}{(item.Namespace is null ? "" : $" from {item.Namespace}")}. This can't be undone."
    };

    public override string Kubectl(ResourceType type, KubeObject item, ActionInput input) =>
        $"kubectl delete {Ref(type, item)}{NamespaceFlag(type, item)}";

    public override async Task<ActionResult> ExecuteAsync(ActionContext context, ActionInput input, bool dryRun, CancellationToken cancellationToken = default)
    {
        var options = new JsonObject { ["kind"] = "DeleteOptions", ["apiVersion"] = "v1", ["propagationPolicy"] = "Background" }.ToJsonString();
        await context.Api.DeleteAsync(ObjectPath(context) + Query(dryRun, fieldManager: false), options, cancellationToken);
        return new ActionResult(true, dryRun
            ? $"Dry run: {context.Item.Name} can be deleted (nothing was changed)."
            : $"Deleted {context.Type.Kind} {context.Item.Name}.");
    }
}

/// <summary>All actions, in the order they're offered.</summary>
public static class ResourceActions
{
    public static readonly IReadOnlyList<ResourceAction> All =
    [
        new ScaleAction(),
        new RolloutRestartAction(),
        new PauseRolloutAction(pause: true),
        new PauseRolloutAction(pause: false),
        new RollbackAction(),
        new SuspendCronJobAction(suspend: true),
        new SuspendCronJobAction(suspend: false),
        new TriggerCronJobAction(),
        new CordonAction(cordon: true),
        new CordonAction(cordon: false),
        new DrainAction(),
        new DeleteAction()
    ];

    public static IReadOnlyList<ResourceAction> For(ResourceType type, KubeObject item) =>
        All.Where(a => a.AppliesTo(type, item)).ToList();

    /// <summary>
    /// Runs an action, turning API errors into a failed result (with a readable message) rather than an exception.
    /// </summary>
    public static async Task<ActionResult> RunAsync(ResourceAction action, ActionContext context, ActionInput input, bool dryRun,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await action.ExecuteAsync(context, input, dryRun, cancellationToken);
        }
        catch (KubeApiException e) when (e.StatusCode == HttpStatusCode.UnprocessableEntity && e.Message.Contains("rejected our request"))
        {
            return new ActionResult(false, "The object changed while the action ran; nothing was applied. Try again.");
        }
        catch (KubeApiException e)
        {
            return new ActionResult(false, KubeApiMessages.Simplify(e.Message));
        }
    }
}
