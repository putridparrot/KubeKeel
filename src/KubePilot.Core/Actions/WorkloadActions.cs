using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using KubePilot.Api;
using KubePilot.Editing;
using KubePilot.Resources;

namespace KubePilot.Actions;

/// <summary>Set the replica count through the scale subresource (kubectl scale).</summary>
public sealed class ScaleAction : ResourceAction
{
    public override string Id => "scale";

    // scales through the scale subresource
    public override IReadOnlyList<Permission> Requires(ResourceType type, KubeObject item) =>
        [new Permission("patch", type.Group, type.Plural, "scale", item.Namespace, item.Name)];
    public override string Title => "Scale";
    public override ActionInputs Inputs => ActionInputs.Replicas;

    public override bool AppliesTo(ResourceType type, KubeObject item) =>
        Is(type, "apps", "Deployment", "StatefulSet", "ReplicaSet") || Is(type, "", "ReplicationController");

    public override ActionInput DefaultInput(KubeObject item) => new() { Replicas = (int)(item.GetInt64("spec", "replicas") ?? 1) };

    public override string Describe(ResourceType type, KubeObject item, ActionInput input)
    {
        var current = item.GetInt64("spec", "replicas") ?? 1;
        return input.Replicas == 0
            ? $"Scale {item.Name} from {current} to 0 replicas. All its pods will be stopped."
            : $"Scale {item.Name} from {current} to {input.Replicas} replica{(input.Replicas == 1 ? "" : "s")}.";
    }

    public override string Kubectl(ResourceType type, KubeObject item, ActionInput input) =>
        $"kubectl scale {Ref(type, item)} --replicas={input.Replicas}{NamespaceFlag(type, item)}";

    public override async Task<ActionResult> ExecuteAsync(ActionContext context, ActionInput input, bool dryRun, CancellationToken cancellationToken = default)
    {
        if (input.Replicas < 0)
        {
            return new ActionResult(false, "Replicas can't be negative.");
        }

        var body = new JsonObject { ["spec"] = new JsonObject { ["replicas"] = input.Replicas } }.ToJsonString();
        await context.Api.PatchAsync($"{ObjectPath(context)}/scale{Query(dryRun)}", PatchTypes.MergePatch, body, cancellationToken);
        return new ActionResult(true, $"Scaled {context.Item.Name} to {input.Replicas}{DryRunNote(dryRun)}.");
    }
}

/// <summary>Restart all pods by changing a template annotation (kubectl rollout restart).</summary>
public sealed class RolloutRestartAction : ResourceAction
{
    public const string Annotation = "kubectl.kubernetes.io/restartedAt";

    public override string Id => "restart";
    public override string Title => "Restart";

    public override bool AppliesTo(ResourceType type, KubeObject item) => Is(type, "apps", "Deployment", "StatefulSet", "DaemonSet");

    public override string Describe(ResourceType type, KubeObject item, ActionInput input) =>
        $"Replace every pod of {item.Name} with a new one, following its rollout strategy (no downtime with enough replicas and a rolling update).";

    public override string Kubectl(ResourceType type, KubeObject item, ActionInput input) =>
        $"kubectl rollout restart {Ref(type, item)}{NamespaceFlag(type, item)}";

    public override async Task<ActionResult> ExecuteAsync(ActionContext context, ActionInput input, bool dryRun, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var body = new JsonObject
        {
            ["spec"] = new JsonObject
            {
                ["template"] = new JsonObject
                {
                    ["metadata"] = new JsonObject { ["annotations"] = new JsonObject { [Annotation] = now } }
                }
            }
        }.ToJsonString();

        await context.Api.PatchAsync(ObjectPath(context) + Query(dryRun), PatchTypes.MergePatch, body, cancellationToken);
        return new ActionResult(true, $"Restarting {context.Item.Name}{DryRunNote(dryRun)}.");
    }
}

/// <summary>Pause or resume a Deployment's rollout (kubectl rollout pause/resume).</summary>
public sealed class PauseRolloutAction(bool pause) : ResourceAction
{
    public override string Id => pause ? "pause" : "resume";
    public override string Title => pause ? "Pause rollout" : "Resume rollout";

    public override bool AppliesTo(ResourceType type, KubeObject item) =>
        Is(type, "apps", "Deployment") && IsPaused(item) != pause;

    private static bool IsPaused(KubeObject item) => item.Get("spec", "paused") is { ValueKind: JsonValueKind.True };

    public override string Describe(ResourceType type, KubeObject item, ActionInput input) => pause
        ? $"Stop {item.Name} from rolling out changes to its pod template until it's resumed."
        : $"Let {item.Name} roll out any pod template changes made while it was paused.";

    public override string Kubectl(ResourceType type, KubeObject item, ActionInput input) =>
        $"kubectl rollout {(pause ? "pause" : "resume")} {Ref(type, item)}{NamespaceFlag(type, item)}";

    public override async Task<ActionResult> ExecuteAsync(ActionContext context, ActionInput input, bool dryRun, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["spec"] = new JsonObject { ["paused"] = pause } }.ToJsonString();
        await context.Api.PatchAsync(ObjectPath(context) + Query(dryRun), PatchTypes.MergePatch, body, cancellationToken);
        return new ActionResult(true, $"{(pause ? "Paused" : "Resumed")} {context.Item.Name}{DryRunNote(dryRun)}.");
    }
}

/// <summary>
/// Roll a Deployment back to the previous revision (kubectl rollout undo): copy the pod template from the
/// ReplicaSet of the previous revision.
/// </summary>
public sealed class RollbackAction : ResourceAction
{
    public const string RevisionAnnotation = "deployment.kubernetes.io/revision";

    public override string Id => "rollback";
    public override string Title => "Roll back";
    public override bool IsDangerous => true;

    public override bool AppliesTo(ResourceType type, KubeObject item) =>
        Is(type, "apps", "Deployment") && Revision(item) > 1;

    public override string Describe(ResourceType type, KubeObject item, ActionInput input) =>
        $"Roll {item.Name} back from revision {Revision(item)} to the previous revision's pod template.";

    public override string Kubectl(ResourceType type, KubeObject item, ActionInput input) =>
        $"kubectl rollout undo {Ref(type, item)}{NamespaceFlag(type, item)}";

    public override async Task<ActionResult> ExecuteAsync(ActionContext context, ActionInput input, bool dryRun, CancellationToken cancellationToken = default)
    {
        var deployment = context.Item;
        var current = Revision(deployment);

        var list = await context.Api.GetAsync($"/apis/apps/v1/namespaces/{Uri.EscapeDataString(deployment.Namespace ?? "default")}/replicasets", cancellationToken);
        var owned = list.TryGetProperty("items", out var items)
            ? items.EnumerateArray()
                .Select(e => new KubeObject(e, "ReplicaSet", "apps/v1"))
                .Where(rs => rs.GetArray("metadata", "ownerReferences").Any(o => o.TryGetProperty("uid", out var uid) && uid.GetString() == deployment.Uid))
                .ToList()
            : [];

        var previous = owned
            .Select(rs => (ReplicaSet: rs, Revision: Revision(rs)))
            .Where(r => r.Revision > 0 && r.Revision < current)
            .OrderByDescending(r => r.Revision)
            .FirstOrDefault();

        if (previous.ReplicaSet is null)
        {
            return new ActionResult(false, $"There's no earlier revision of {deployment.Name} to roll back to (its old ReplicaSets may have been cleaned up; see spec.revisionHistoryLimit).");
        }

        var template = JsonNode.Parse(previous.ReplicaSet.Get("spec", "template")!.Value.GetRawText())!.AsObject();
        // the controller adds this label to each ReplicaSet's copy; it must not be in the Deployment's template
        ((template["metadata"] as JsonObject)?["labels"] as JsonObject)?.Remove("pod-template-hash");

        var patch = JsonPatch.Serialize(
        [
            new JsonPatchOperation(JsonPatchOperation.Test, "/metadata/resourceVersion", JsonValue.Create(deployment.ResourceVersion)),
            new JsonPatchOperation(JsonPatchOperation.Replace, "/spec/template", template)
        ]);

        await context.Api.PatchAsync(ObjectPath(context) + Query(dryRun), PatchTypes.JsonPatch, patch, cancellationToken);

        var images = previous.ReplicaSet.GetArray("spec", "template", "spec", "containers")
            .Select(c => c.TryGetProperty("image", out var image) ? image.GetString() : null)
            .OfType<string>();
        return new ActionResult(true, $"Rolled {deployment.Name} back to revision {previous.Revision}{DryRunNote(dryRun)}.",
            [$"Images: {string.Join(", ", images)}"]);
    }

    public static int Revision(KubeObject item) =>
        item.Annotations.TryGetValue(RevisionAnnotation, out var value) && int.TryParse(value, out var revision) ? revision : 0;
}

/// <summary>Suspend or resume a CronJob's schedule.</summary>
public sealed class SuspendCronJobAction(bool suspend) : ResourceAction
{
    public override string Id => suspend ? "suspend" : "unsuspend";
    public override string Title => suspend ? "Suspend" : "Resume";

    public override bool AppliesTo(ResourceType type, KubeObject item) =>
        Is(type, "batch", "CronJob") && (item.Get("spec", "suspend") is { ValueKind: JsonValueKind.True }) != suspend;

    public override string Describe(ResourceType type, KubeObject item, ActionInput input) => suspend
        ? $"Stop {item.Name} from starting new Jobs on its schedule ({item.GetString("spec", "schedule")}). Running Jobs aren't affected."
        : $"Start running {item.Name} on its schedule ({item.GetString("spec", "schedule")}) again.";

    public override string Kubectl(ResourceType type, KubeObject item, ActionInput input) =>
        $"kubectl patch {Ref(type, item)}{NamespaceFlag(type, item)} -p '{{\"spec\":{{\"suspend\":{(suspend ? "true" : "false")}}}}}'";

    public override async Task<ActionResult> ExecuteAsync(ActionContext context, ActionInput input, bool dryRun, CancellationToken cancellationToken = default)
    {
        var body = new JsonObject { ["spec"] = new JsonObject { ["suspend"] = suspend } }.ToJsonString();
        await context.Api.PatchAsync(ObjectPath(context) + Query(dryRun), PatchTypes.MergePatch, body, cancellationToken);
        return new ActionResult(true, $"{(suspend ? "Suspended" : "Resumed")} {context.Item.Name}{DryRunNote(dryRun)}.");
    }
}

/// <summary>Start a Job from a CronJob's template now (kubectl create job --from=cronjob/...).</summary>
public sealed class TriggerCronJobAction : ResourceAction
{
    public override string Id => "trigger";

    // creates a Job from the CronJob's template
    public override IReadOnlyList<Permission> Requires(ResourceType type, KubeObject item) =>
        [new Permission("create", "batch", "jobs", null, item.Namespace)];
    public override string Title => "Run now";

    public override bool AppliesTo(ResourceType type, KubeObject item) => Is(type, "batch", "CronJob");

    public override string Describe(ResourceType type, KubeObject item, ActionInput input) =>
        $"Create a Job from {item.Name}'s template and run it now, outside the schedule.";

    public override string Kubectl(ResourceType type, KubeObject item, ActionInput input) =>
        $"kubectl create job {JobName(item.Name, "<suffix>")} --from={Ref(type, item)}{NamespaceFlag(type, item)}";

    public override async Task<ActionResult> ExecuteAsync(ActionContext context, ActionInput input, bool dryRun, CancellationToken cancellationToken = default)
    {
        var cronJob = context.Item;
        var ns = cronJob.Namespace ?? "default";
        var name = JobName(cronJob.Name, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)[^6..]);

        if (cronJob.Get("spec", "jobTemplate") is not { } jobTemplate)
        {
            return new ActionResult(false, $"{cronJob.Name} has no job template.");
        }

        var template = JsonNode.Parse(jobTemplate.GetRawText())!.AsObject();
        var templateMetadata = template["metadata"] as JsonObject;
        var annotations = templateMetadata?["annotations"]?.DeepClone() as JsonObject ?? new JsonObject();
        annotations["cronjob.kubernetes.io/instantiate"] = "manual";

        var job = new JsonObject
        {
            ["apiVersion"] = "batch/v1",
            ["kind"] = "Job",
            ["metadata"] = new JsonObject
            {
                ["name"] = name,
                ["namespace"] = ns,
                ["labels"] = templateMetadata?["labels"]?.DeepClone(),
                ["annotations"] = annotations,
                // owned by the CronJob like a scheduled run, so it's cleaned up with it
                ["ownerReferences"] = new JsonArray(new JsonObject
                {
                    ["apiVersion"] = "batch/v1",
                    ["kind"] = "CronJob",
                    ["name"] = cronJob.Name,
                    ["uid"] = cronJob.Uid,
                    ["controller"] = true,
                    ["blockOwnerDeletion"] = true
                })
            },
            ["spec"] = template["spec"]?.DeepClone()
        };

        await context.Api.PostAsync($"/apis/batch/v1/namespaces/{Uri.EscapeDataString(ns)}/jobs{Query(dryRun)}", job.ToJsonString(), cancellationToken);
        return new ActionResult(true, $"Started Job {name}{DryRunNote(dryRun)}.",
            Navigate: dryRun ? null : $"/r/batch/v1/jobs?select={Uri.EscapeDataString($"{ns}/{name}")}");
    }

    // object names are at most 63 characters for Jobs (their pods get labels from the name)
    public static string JobName(string cronJobName, string suffix)
    {
        var tail = $"-manual-{suffix}";
        var head = cronJobName.Length + tail.Length > 63 ? cronJobName[..(63 - tail.Length)].TrimEnd('-') : cronJobName;
        return head + tail;
    }
}
