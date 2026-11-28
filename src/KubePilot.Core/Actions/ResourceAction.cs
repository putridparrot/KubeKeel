using KubePilot.Api;
using KubePilot.Resources;

namespace KubePilot.Actions;

/// <summary>What an action runs against.</summary>
public sealed record ActionContext(IKubeApi Api, ResourceType Type, KubeObject Item);

/// <summary>Options an action may ask for (only the ones it declares are shown).</summary>
public sealed record ActionInput
{
    /// <summary>For Scale.</summary>
    public int Replicas { get; init; }

    /// <summary>For Drain: evict pods that use emptyDir volumes (their local data is lost; kubectl --delete-emptydir-data).</summary>
    public bool DeleteEmptyDirData { get; init; }

    /// <summary>For Drain: also evict pods no controller will recreate (kubectl --force).</summary>
    public bool Force { get; init; }
}

[Flags]
public enum ActionInputs
{
    None = 0,
    Replicas = 1,
    DrainOptions = 2
}

/// <param name="Navigate">Somewhere worth going afterwards, e.g. the Job created by "Run now".</param>
public sealed record ActionResult(bool Success, string Message, IReadOnlyList<string>? Details = null, string? Navigate = null);

/// <summary>
/// An operation on one object (scale, restart, delete...). Every action can say what kubectl command does the
/// same thing, and can be dry-run (the API server validates it without saving).
/// </summary>
public abstract class ResourceAction
{
    public abstract string Id { get; }
    public abstract string Title { get; }

    /// <summary>Destructive or disruptive; shown with a warning style.</summary>
    public virtual bool IsDangerous => false;

    public virtual ActionInputs Inputs => ActionInputs.None;

    public abstract bool AppliesTo(ResourceType type, KubeObject item);

    /// <summary>Explains what will happen, for the confirmation dialog.</summary>
    public abstract string Describe(ResourceType type, KubeObject item, ActionInput input);

    /// <summary>The equivalent kubectl command.</summary>
    public abstract string Kubectl(ResourceType type, KubeObject item, ActionInput input);

    /// <summary>Whether the user must type the object's name to confirm (for very destructive actions).</summary>
    public virtual bool RequiresTypedConfirmation(ResourceType type, KubeObject item) => false;

    /// <summary>Starting values for the inputs (e.g. the current replica count).</summary>
    public virtual ActionInput DefaultInput(KubeObject item) => new();

    public abstract Task<ActionResult> ExecuteAsync(ActionContext context, ActionInput input, bool dryRun, CancellationToken cancellationToken = default);

    /// <summary>
    /// The permissions the action needs, checked before offering it (kubectl auth can-i). Most actions patch the
    /// object; others override this (delete, the scale subresource, creating a Job...).
    /// </summary>
    public virtual IReadOnlyList<Permission> Requires(ResourceType type, KubeObject item) =>
        [new Permission("patch", type.Group, type.Plural, null, type.Namespaced ? item.Namespace : null, item.Name)];

    protected static string Ref(ResourceType type, KubeObject item) => $"{type.KubectlName}/{item.Name}";

    protected static string NamespaceFlag(ResourceType type, KubeObject item) =>
        type.Namespaced && item.Namespace is not null ? $" -n {item.Namespace}" : "";

    protected static string Query(bool dryRun, bool fieldManager = true)
    {
        var parameters = new[] { fieldManager ? $"fieldManager={AppIdentity.FieldManager}" : null, dryRun ? "dryRun=All" : null }
            .OfType<string>()
            .ToList();
        return parameters.Count == 0 ? string.Empty : "?" + string.Join("&", parameters);
    }

    protected static string ObjectPath(ActionContext context) => context.Type.ObjectPath(context.Item.Namespace, context.Item.Name);

    protected static bool Is(ResourceType type, string group, params string[] kinds) =>
        type.Group == group && kinds.Contains(type.Kind);

    protected static string DryRunNote(bool dryRun) => dryRun ? " (dry run: nothing was changed)" : "";
}
