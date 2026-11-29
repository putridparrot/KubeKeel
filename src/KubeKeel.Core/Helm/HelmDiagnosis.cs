using System.Text.Json;
using KubeKeel.Api;
using KubeKeel.Insights;
using KubeKeel.Resources;

namespace KubeKeel.Helm;

/// <summary>What Helm's own record says went wrong, in plain words.</summary>
/// <param name="Look">Where the evidence is likely to be: the release's objects, its hooks, or neither.</param>
public sealed record HelmExplanation(string Headline, string Explanation, HelmLook Look);

[Flags]
public enum HelmLook { Nothing = 0, Objects = 1, Hooks = 2 }

/// <summary>An object behind the problem, and what's wrong with it.</summary>
/// <param name="Details">What the Insights rules (and its own status) say about it and its pods.</param>
public sealed record HelmCause(string Kind, string? Namespace, string Name, string Summary, IReadOnlyList<string> Details)
{
    /// <summary>The last lines a failing pod logged (its previous run's, when it has restarted), and which pod and container.</summary>
    public IReadOnlyList<string> LogTail { get; init; } = [];

    public string? LogPod { get; init; }
    public string? LogContainer { get; init; }
}

/// <summary>Why a release is failed, stuck or unhealthy, with the evidence and what to do next.</summary>
/// <param name="Healthy">Nothing wrong was found (a deployed release whose objects are all fine).</param>
/// <param name="RollbackTo">The last revision that deployed, to offer a rollback to.</param>
public sealed record HelmDiagnosis(
    HelmExplanation Explanation,
    IReadOnlyList<HelmCause> Causes,
    IReadOnlyList<ClusterEvent> Events,
    IReadOnlyList<string> NextSteps,
    HelmRelease? RollbackTo,
    bool Healthy)
{
    /// <summary>Things that couldn't be checked (not allowed to list pods, say).</summary>
    public IReadOnlyList<string> Gaps { get; init; } = [];
}

/// <summary>
/// "Why did my Helm release fail?": Helm's own message (from the release record), read for what it means, plus the
/// evidence in the cluster: its objects that aren't ready and why (the Insights health rules over them and their
/// pods), failed hook Jobs, the last lines a failing pod logged, recent warning events, and the revision to roll back to.
/// </summary>
public static class HelmDiagnoser
{
    /// <summary>Pending this long, a release is stuck rather than busy.</summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(10);

    private const int MaxLogPods = 3;
    private const int MaxWorkloads = 20;
    private const int LogLines = 15;
    private const int MaxEvents = 15;

    // ---------- what Helm's message means ----------

    public static HelmExplanation Explain(HelmRelease release, DateTimeOffset now)
    {
        var message = release.Description ?? "";
        bool Says(params string[] phrases) => phrases.Any(p => message.Contains(p, StringComparison.OrdinalIgnoreCase));

        if (release.IsPending)
        {
            var since = release.LastDeployed is { } t ? now - t : TimeSpan.Zero;
            return since < StuckAfter
                ? new HelmExplanation($"Helm is still working on it ({release.Status})",
                    "An install, upgrade or rollback is running. If it waits for objects to be ready (--wait), the objects below show what it's waiting for.",
                    HelmLook.Objects | HelmLook.Hooks)
                : new HelmExplanation($"Stuck in {release.Status}",
                    $"Helm recorded an operation as started {FormatAge(since)} ago and never finished it, usually because the helm command " +
                    "was interrupted (a cancelled pipeline, a closed terminal, a timeout in CI). Until it's cleared, every further " +
                    "upgrade fails with \"another operation is in progress\".",
                    HelmLook.Objects);
        }

        if (!release.IsFailed)
        {
            return new HelmExplanation(release.Status == "deployed" ? "Deployed" : $"Status: {release.Status}",
                "Helm finished without an error. The objects below are checked anyway: Helm only waits for them when asked to (--wait).",
                HelmLook.Objects);
        }

        if (Says("timed out waiting for the condition", "context deadline exceeded", "timed out"))
        {
            return new HelmExplanation("Its objects didn't become ready in time",
                "Helm waited (--wait, or --atomic) for the release's workloads and Jobs to be ready, and gave up at its timeout. " +
                "The cause is in the objects: the ones not ready are below, with why.",
                HelmLook.Objects | HelmLook.Hooks);
        }

        // Helm's own phrases ("post-upgrade hooks failed"), not just "hook": an admission webhook isn't one
        if (Says("hooks failed", "hook failed", "pre-install", "post-install", "pre-upgrade", "post-upgrade", "pre-rollback", "post-rollback")
            || release.Hooks.Any(h => h.Failed))
        {
            return new HelmExplanation("A hook failed",
                "Charts run hooks (usually Jobs, such as database migrations) before or after installing or upgrading. One of " +
                "them failed, so Helm stopped. Its Job and the last lines it logged are below.",
                HelmLook.Hooks | HelmLook.Objects);
        }

        if (Says("another operation", "in progress"))
        {
            return new HelmExplanation("Another Helm operation was in the way",
                "Helm refused because it thought an install, upgrade or rollback was still running (an earlier one left pending). " +
                "Clear the stuck one (roll back to the last good revision), then try again.",
                HelmLook.Nothing);
        }

        if (Says("field is immutable", "cannot patch", "may not change"))
        {
            return new HelmExplanation("It tried to change something that can't be changed",
                "Some fields can't be updated in place (a Deployment's selector, a Service's clusterIP, a Job's template). " +
                "The object has to be deleted and created again (helm upgrade --force does that, with a brief outage), or the " +
                "chart's change reverted.",
                HelmLook.Nothing);
        }

        if (Says("already exists", "invalid ownership metadata", "exists and cannot be imported"))
        {
            return new HelmExplanation("An object it wants to create already exists",
                "The chart creates an object that's already there and wasn't made by this release (another release, or kubectl). " +
                "Helm won't take it over unless it's labelled app.kubernetes.io/managed-by=Helm and annotated " +
                "meta.helm.sh/release-name and meta.helm.sh/release-namespace, or deleted first.",
                HelmLook.Nothing);
        }

        if (Says("no matches for kind", "unable to recognize", "unable to build kubernetes objects", "ensure CRDs are installed"))
        {
            return new HelmExplanation("The cluster doesn't know one of its kinds",
                "The chart uses a kind or API version the cluster doesn't serve: a CustomResourceDefinition that isn't installed " +
                "(install the operator or CRDs first), or an API removed in this Kubernetes version (for example " +
                "policy/v1beta1 PodDisruptionBudget, removed in 1.25): the chart needs a newer version.",
                HelmLook.Nothing);
        }

        if (Says("admission webhook", "denied the request"))
        {
            return new HelmExplanation("A policy refused it",
                "An admission webhook (Gatekeeper, Kyverno, a cloud provider's policy) rejected one of its objects. Helm's message " +
                "says which policy and why; change the values (or ask for an exception) to meet it.",
                HelmLook.Nothing);
        }

        if (Says("exceeded quota", "forbidden"))
        {
            return Says("exceeded quota")
                ? new HelmExplanation("The namespace's quota is used up",
                    "A ResourceQuota refused the new objects. Raise the quota, free some of it, or ask for less (requests, replicas).",
                    HelmLook.Objects)
                : new HelmExplanation("Not allowed",
                    "The account running helm isn't allowed to create or change one of its objects (RBAC). Helm's message names the verb and resource.",
                    HelmLook.Nothing);
        }

        return new HelmExplanation("Failed",
            "Helm's message is below. The release's objects are checked too, in case they show why.",
            HelmLook.Objects | HelmLook.Hooks);
    }

    // ---------- the evidence ----------

    /// <summary>Gathers the evidence: reads the release's objects (and hooks', pods', events) from the cluster.</summary>
    /// <param name="rules">The Insights rules to judge objects and pods by (the health ones are used).</param>
    public static async Task<HelmDiagnosis> DiagnoseAsync(IKubeApi api, DiscoveryResult discovery, HelmReleaseHistory history,
        IEnumerable<InsightRule> rules, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var release = history.Latest;
        var explanation = Explain(release, now);
        var gaps = new List<string>();
        var objects = new List<KubeObject>();

        if (explanation.Look.HasFlag(HelmLook.Objects))
        {
            foreach (var (obj, live) in await ReadManifestAsync(api, discovery, release, cancellationToken))
            {
                if (live is not null)
                {
                    objects.Add(live);
                }
            }
        }

        // hooks: their Jobs (when Helm's delete policy left them), for a failed or running hook
        if (explanation.Look.HasFlag(HelmLook.Hooks) || release.Hooks.Any(h => h.Failed))
        {
            foreach (var hook in release.Hooks.Where(h => h.Failed || h.Phase == "Running"))
            {
                if (discovery.Types.FirstOrDefault(t => t.Kind == hook.Kind && t.CanList) is { } type
                    && await TryGetAsync(api, type, type.Namespaced ? release.Namespace : null, hook.Name, cancellationToken) is { } live)
                {
                    objects.Add(live);
                }
            }
        }

        // every workload's pods, not just the unhealthy-looking ones': in a failed rollout the old pods keep a Deployment
        // "available" while the new ones crash, and those are where the reason is (only pods with problems are listed)
        var workloads = objects.Where(o => o.Kind is "Deployment" or "StatefulSet" or "DaemonSet" or "Job").Take(MaxWorkloads).ToList();
        var pods = new List<KubeObject>();
        foreach (var workload in workloads)
        {
            try
            {
                pods.AddRange(await PodsOfAsync(api, workload, cancellationToken));
            }
            catch (KubeApiException e)
            {
                gaps.Add($"couldn't list {workload.Name}'s pods: {e.Message}");
            }
        }

        // what the health rules say about all of it (judged one object at a time: no scan of the whole cluster)
        var healthRules = rules.Where(r => r.Category == InsightCategory.Health || r.Analyzer is "oom-killed").ToList();
        var findings = InsightEngine.Evaluate(healthRules, new InsightInput([.. objects, .. pods], now) { Complete = false });

        var causes = new List<HelmCause>();
        foreach (var hook in release.Hooks.Where(h => h.Failed))
        {
            if (!objects.Any(o => o.Kind == hook.Kind && o.Name == hook.Name))
            {
                causes.Add(new HelmCause(hook.Kind, release.Namespace, hook.Name, $"{string.Join(", ", hook.Events)} hook failed",
                    ["It's gone now (its hook-delete-policy removed it), so its logs are too. Run the upgrade again and watch it, or set helm.sh/hook-delete-policy to keep failed hooks."]));
            }
        }

        foreach (var obj in objects.Concat(pods))
        {
            var about = findings.Where(f => ReferenceEquals(f.Object, obj)).Select(f => f.Message).Distinct().ToList();
            var health = ResourceHealth.Supports(TypeOf(discovery, obj)) ? ResourceHealth.Of(obj, now) : Health.Ok;
            if (about.Count == 0 && health.Level == HealthLevel.Ok)
            {
                continue;
            }

            var hook = release.Hooks.FirstOrDefault(h => h.Kind == obj.Kind && h.Name == obj.Name);
            causes.Add(new HelmCause(obj.Kind ?? "", obj.Namespace, obj.Name,
                hook is not null ? $"{string.Join(", ", hook.Events)} hook {hook.Phase.ToLowerInvariant()}" : health.Reason ?? "",
                about));
        }

        // the last lines the failing pods logged (their previous run, when they've restarted)
        var logged = 0;
        for (var i = 0; i < causes.Count && logged < MaxLogPods; i++)
        {
            if (causes[i].Kind != "Pod" || pods.FirstOrDefault(p => p.Name == causes[i].Name) is not { } pod || FailingContainer(pod) is not { } container)
            {
                continue;
            }

            var tail = await LogTailAsync(api, pod, container.Name, container.Restarted, cancellationToken);
            if (tail.Count > 0)
            {
                causes[i] = causes[i] with { LogTail = tail, LogPod = pod.Name, LogContainer = container.Name };
                logged++;
            }
        }

        var events = await WarningEventsAsync(api, release, objects.Concat(pods).Select(o => o.Name).ToHashSet(), gaps, cancellationToken);
        var rollbackTo = history.Revisions.Where(r => r.Revision < release.Revision && r.Status is "deployed" or "superseded").MaxBy(r => r.Revision);
        var healthy = !release.IsFailed && !release.IsPending && causes.Count == 0;

        return new HelmDiagnosis(explanation, OrderCauses(causes), events, NextSteps(release, explanation, causes, rollbackTo, now), rollbackTo, healthy)
        {
            Gaps = gaps
        };
    }

    /// <summary>What to do next, in order.</summary>
    public static IReadOnlyList<string> NextSteps(HelmRelease release, HelmExplanation explanation, IReadOnlyList<HelmCause> causes, HelmRelease? rollbackTo, DateTimeOffset now)
    {
        var steps = new List<string>();
        if (causes.Any(c => c.LogTail.Count > 0))
        {
            steps.Add("Read the logs below: a pod that exits at start-up usually says why in its last lines.");
        }

        if (causes.Count > 0)
        {
            steps.Add("Open each object below for its events and status; the Insights page has fixes for some of what's listed.");
        }

        if (release.IsPending && now - (release.LastDeployed ?? now) >= StuckAfter && rollbackTo is not null)
        {
            steps.Add($"Roll back to revision {rollbackTo.Revision} to clear the stuck operation, then upgrade again.");
        }
        else if (release.IsFailed && rollbackTo is not null)
        {
            steps.Add($"To get back to what worked while you fix it: roll back to revision {rollbackTo.Revision} ({rollbackTo.ChartLabel}).");
        }
        else if (release.IsFailed && rollbackTo is null && release.Revision == 1)
        {
            steps.Add("It's the first install, so there's nothing to roll back to: fix the values and upgrade, or uninstall and install again.");
        }

        if (explanation.Look == HelmLook.Nothing && causes.Count == 0)
        {
            steps.Add("Helm's message says exactly which object and field; fix that in the chart or its values, then upgrade.");
        }

        return steps;
    }

    // ---------- reading the cluster ----------

    private static async Task<IReadOnlyList<(ManifestObject Object, KubeObject? Live)>> ReadManifestAsync(IKubeApi api, DiscoveryResult discovery,
        HelmRelease release, CancellationToken cancellationToken)
    {
        using var throttle = new SemaphoreSlim(6);
        return await Task.WhenAll(HelmReleases.ManifestObjects(release.Manifest).Select(async obj =>
        {
            if (discovery.FindKind(obj.ApiVersion, obj.Kind) is not { } type)
            {
                return (obj, (KubeObject?)null);
            }

            await throttle.WaitAsync(cancellationToken);
            try
            {
                return (obj, await TryGetAsync(api, type, type.Namespaced ? obj.Namespace ?? release.Namespace : null, obj.Name, cancellationToken));
            }
            finally
            {
                throttle.Release();
            }
        }));
    }

    private static async Task<KubeObject?> TryGetAsync(IKubeApi api, ResourceType type, string? ns, string name, CancellationToken cancellationToken)
    {
        try
        {
            return new KubeObject(await api.GetAsync(type.ObjectPath(ns, name), cancellationToken), type.Kind, type.GroupVersion);
        }
        catch (KubeApiException)
        {
            return null; // gone (or not allowed): nothing to judge
        }
    }

    /// <summary>The label selector query for a workload's pods (from spec.selector.matchLabels).</summary>
    public static string? SelectorQuery(KubeObject workload) =>
        workload.Get("spec", "selector", "matchLabels") is { ValueKind: JsonValueKind.Object } labels && labels.EnumerateObject().Any()
            ? string.Join(",", labels.EnumerateObject().Select(p => $"{p.Name}={p.Value.GetString()}"))
            : null;

    private static async Task<IReadOnlyList<KubeObject>> PodsOfAsync(IKubeApi api, KubeObject workload, CancellationToken cancellationToken)
    {
        if (SelectorQuery(workload) is not { } selector || workload.Namespace is not { } ns)
        {
            return [];
        }

        var list = await api.GetAsync($"/api/v1/namespaces/{Uri.EscapeDataString(ns)}/pods?labelSelector={Uri.EscapeDataString(selector)}&limit=50", cancellationToken);
        return list.TryGetProperty("items", out var items)
            ? items.EnumerateArray().Select(p => new KubeObject(p.Clone(), "Pod", "v1")).ToList()
            : [];
    }

    /// <summary>The container to read logs from: one that has restarted (its previous run), or isn't running.</summary>
    public static (string Name, bool Restarted)? FailingContainer(KubeObject pod)
    {
        foreach (var status in pod.GetArray("status", "initContainerStatuses").Concat(pod.GetArray("status", "containerStatuses")))
        {
            var name = status.TryGetProperty("name", out var n) ? n.GetString() : null;
            var restarts = status.TryGetProperty("restartCount", out var r) && r.TryGetInt64(out var count) ? count : 0;
            var ready = status.TryGetProperty("ready", out var rd) && rd.ValueKind == JsonValueKind.True;
            var terminated = status.TryGetProperty("state", out var state) && state.TryGetProperty("terminated", out var t)
                && t.TryGetProperty("exitCode", out var code) && code.GetInt32() != 0;
            if (name is not null && (restarts > 0 || terminated || !ready))
            {
                return (name, restarts > 0 && !terminated);
            }
        }

        return null;
    }

    private static async Task<IReadOnlyList<string>> LogTailAsync(IKubeApi api, KubeObject pod, string container, bool previous, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var lines = new List<string>();
        try
        {
            var path = $"/api/v1/namespaces/{Uri.EscapeDataString(pod.Namespace ?? "default")}/pods/{Uri.EscapeDataString(pod.Name)}/log" +
                       $"?container={Uri.EscapeDataString(container)}&tailLines={LogLines}{(previous ? "&previous=true" : "")}";
            await foreach (var line in api.StreamLinesAsync(path, timeout.Token))
            {
                lines.Add(line);
            }
        }
        catch (Exception e) when (e is KubeApiException or OperationCanceledException or HttpRequestException or IOException)
        {
            // no logs (still pulling its image, never started): the findings say why
        }

        return lines;
    }

    private static async Task<IReadOnlyList<ClusterEvent>> WarningEventsAsync(IKubeApi api, HelmRelease release, IReadOnlySet<string> names,
        List<string> gaps, CancellationToken cancellationToken)
    {
        try
        {
            var list = await api.GetAsync($"/api/v1/namespaces/{Uri.EscapeDataString(release.Namespace)}/events?fieldSelector=type%3DWarning&limit=500", cancellationToken);
            var workloads = names.ToList();
            return ClusterEvents.Filter(
                    list.TryGetProperty("items", out var items) ? items.EnumerateArray().Select(e => ClusterEvents.Read(new KubeObject(e.Clone(), "Event", "v1"))) : [],
                    warningsOnly: true, text: null)
                // its objects, their pods, and the ReplicaSets between (named after their Deployment)
                .Where(e => e.ObjectName is { } n && (names.Contains(n) || workloads.Any(w => n.StartsWith(w + "-", StringComparison.Ordinal))))
                .Take(MaxEvents)
                .ToList();
        }
        catch (KubeApiException e)
        {
            gaps.Add($"couldn't read events: {e.Message}");
            return [];
        }
    }

    private static ResourceType TypeOf(DiscoveryResult discovery, KubeObject obj) =>
        discovery.FindKind(obj.ApiVersion, obj.Kind) ?? new ResourceType { Group = "", Version = "v1", Kind = obj.Kind ?? "", Plural = "" };

    // hooks and pods with logs first: they're nearest the cause
    private static IReadOnlyList<HelmCause> OrderCauses(List<HelmCause> causes) =>
        causes.OrderByDescending(c => c.Summary.Contains("hook", StringComparison.Ordinal))
            .ThenByDescending(c => c.LogTail.Count > 0)
            .ThenBy(c => c.Kind == "Pod" ? 0 : 1)
            .ToList();

    private static string FormatAge(TimeSpan span) =>
        span.TotalDays >= 1 ? $"{(int)span.TotalDays}d" : span.TotalHours >= 1 ? $"{(int)span.TotalHours}h" : $"{Math.Max(1, (int)span.TotalMinutes)}m";
}
