using KubePilot.Api;
using KubePilot.Resources;

namespace KubePilot.Actions;

/// <summary>One object's outcome in a bulk run.</summary>
public sealed record BulkResult(KubeObject Item, ActionResult Result);

/// <summary>
/// Running an action on several selected objects at once: which actions make sense for all of them, and running one
/// over each (one after another, so a failure doesn't hide the others' results).
/// </summary>
public static class BulkActions
{
    // need per-object input or care that doesn't scale to many: done one at a time
    private static readonly HashSet<string> SingleOnly = ["drain", "rollback", "scale"];

    /// <summary>
    /// The actions that apply to every one of <paramref name="items"/> and need no input (e.g. Restart, Delete,
    /// Cordon). An action shows only when it applies to all, e.g. Pause only if none are paused.
    /// </summary>
    public static IReadOnlyList<ResourceAction> For(ResourceType type, IReadOnlyList<KubeObject> items)
    {
        if (items.Count == 0)
        {
            return [];
        }

        var perItem = items.Select(i => ResourceActions.For(type, i).Select(a => a.Id).ToHashSet()).ToList();
        return ResourceActions.For(type, items[0])
            .Where(a => a.Inputs == ActionInputs.None && !SingleOnly.Contains(a.Id))
            .Where(a => perItem.All(ids => ids.Contains(a.Id)))
            .ToList();
    }

    /// <summary>Runs the action on each object in turn, reporting progress (done, total) as it goes.</summary>
    public static async Task<IReadOnlyList<BulkResult>> RunAsync(ResourceAction action, IKubeApi api, ResourceType type,
        IReadOnlyList<KubeObject> items, bool dryRun, IProgress<(int Done, int Total)>? progress = null, CancellationToken cancellationToken = default)
    {
        var results = new List<BulkResult>();
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await ResourceActions.RunAsync(action, new ActionContext(api, type, item), action.DefaultInput(item), dryRun, cancellationToken);
            results.Add(new BulkResult(item, result));
            progress?.Report((results.Count, items.Count));
        }

        return results;
    }

    /// <summary>"3 restarted, 1 failed" style summary.</summary>
    public static string Summary(ResourceAction action, IReadOnlyList<BulkResult> results, bool dryRun)
    {
        var ok = results.Count(r => r.Result.Success);
        var failed = results.Count - ok;
        var what = $"{action.Title}: {ok} of {results.Count} succeeded";
        return (dryRun ? "Dry run · " : "") + what + (failed > 0 ? $", {failed} failed" : "");
    }
}
