using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using KubeKeel.Api;
using KubeKeel.Metrics;
using KubeKeel.Resources;

namespace KubeKeel.Insights;

/// <summary>Everything the pending diagnosis looks at, gathered first (<see cref="PendingDiagnoser.DiagnoseAsync"/>) so judging it is a pure function.</summary>
public sealed record PendingInput(KubeObject Pod, DateTimeOffset Now)
{
    public IReadOnlyList<ClusterEvent> PodEvents { get; init; } = [];

    /// <summary>The cluster's nodes; null when they couldn't be listed.</summary>
    public IReadOnlyList<KubeObject>? Nodes { get; init; }

    /// <summary>The pods running on nodes (for what's free on each); null when they couldn't be listed.</summary>
    public IReadOnlyList<KubeObject>? ScheduledPods { get; init; }

    /// <summary>The PersistentVolumeClaims it mounts, by name (null for one that doesn't exist).</summary>
    public IReadOnlyDictionary<string, KubeObject?> Claims { get; init; } = new Dictionary<string, KubeObject?>();

    /// <summary>The StorageClasses those claims name, by name (null for one that doesn't exist).</summary>
    public IReadOnlyDictionary<string, KubeObject?> StorageClasses { get; init; } = new Dictionary<string, KubeObject?>();

    /// <summary>How many replicas its Deployment or StatefulSet wants, when that's known (for anti-affinity).</summary>
    public int? Replicas { get; init; }

    public IReadOnlyList<string> Gaps { get; init; } = [];
}

public sealed record PendingDiagnosis(
    KubeObject Pod,
    bool Scheduled,
    IReadOnlyList<InsightEvidence> Facts,
    IReadOnlyList<DiagnosisCause> Causes,
    IReadOnlyList<ClusterEvent> Events,
    IReadOnlyList<string> Gaps);

/// <summary>
/// "Why is this pod stuck Pending?" Not scheduled: the scheduler's reason for each node, read and checked against the
/// cluster (what it asks for against what's free, the nodes' taints and labels, its volumes). Scheduled but not
/// starting: a volume it can't mount, configuration it can't find, an image it can't pull, an init container that
/// hasn't finished. Each cause with what it's based on and what to do.
/// </summary>
public static partial class PendingDiagnoser
{
    private const int MaxEvents = 15;

    public static PendingDiagnosis Analyze(PendingInput input)
    {
        var pod = input.Pod;
        var scheduled = pod.GetString("spec", "nodeName") is { Length: > 0 };
        var facts = new List<InsightEvidence>();
        var gaps = input.Gaps.ToList();
        var causes = new List<DiagnosisCause>();

        if (pod.GetTime("metadata", "creationTimestamp") is { } created)
        {
            facts.Add(new("pending for", OomHistoryReader.Ago(input.Now - created)));
        }

        var asks = Requests(pod);
        facts.Add(new("it asks for", $"CPU {(asks.Cpu is { } c ? ResourceMetrics.FormatCpu(c) : "none")}, memory {(asks.Memory is { } m ? ResourceMetrics.FormatMemory(m) : "none")}"));

        if (scheduled)
        {
            facts.Add(new("node", pod.GetString("spec", "nodeName")!));
            NotStarting(input, causes, facts);
        }
        else
        {
            if (input.Nodes is { } nodes)
            {
                facts.Add(new("nodes", $"{nodes.Count}{(nodes.Count(Cordoned) is > 0 and var cordoned ? $" ({cordoned} cordoned)" : "")}"));
            }

            NotScheduled(input, asks, causes, facts, gaps);
        }

        var events = input.PodEvents.Where(e => e.IsWarning).OrderByDescending(e => e.LastSeen).Take(MaxEvents).ToList();
        return new PendingDiagnosis(pod, scheduled, facts, causes.OrderBy(c => c.Likelihood).ToList(), events, gaps);
    }

    // ---------- not scheduled ----------

    /// <summary>One of the scheduler's reasons, and on how many nodes (null when it doesn't say).</summary>
    public sealed record SchedulerReason(int? Nodes, string Text);

    /// <summary>
    /// "0/3 nodes are available: 1 node(s) had untolerated taint {…}, 2 Insufficient memory. preemption: …" as its
    /// reasons; the total is the first number. Empty when it isn't a scheduler message.
    /// </summary>
    public static (int? Total, IReadOnlyList<SchedulerReason> Reasons) ParseScheduler(string? message)
    {
        if (message is null || SchedulerMessage().Match(message) is not { Success: true } m)
        {
            return (null, []);
        }

        var reasons = ReasonSplit().Split(m.Groups["reasons"].Value.Trim().TrimEnd('.'))
            .Select(r => r.Trim())
            .Where(r => r.Length > 0)
            .Select(r => CountedReason().Match(r) is { Success: true } counted
                ? new SchedulerReason(int.Parse(counted.Groups["n"].Value, CultureInfo.InvariantCulture), counted.Groups["text"].Value)
                : new SchedulerReason(null, r))
            .ToList();
        return (int.Parse(m.Groups["total"].Value, CultureInfo.InvariantCulture), reasons);
    }

    private static void NotScheduled(PendingInput input, Usage asks, List<DiagnosisCause> causes, List<InsightEvidence> facts, List<string> gaps)
    {
        var pod = input.Pod;
        var message = pod.GetArray("status", "conditions")
            .Where(c => OomDiagnoser.Str(c, "type") == "PodScheduled")
            .Select(c => OomDiagnoser.Str(c, "message")).FirstOrDefault()
            ?? input.PodEvents.Where(e => e.Reason == "FailedScheduling").OrderByDescending(e => e.LastSeen).Select(e => e.Message).FirstOrDefault();

        if (message is null)
        {
            causes.Add(new DiagnosisCause("not-tried", "The scheduler hasn't said anything about it yet", DiagnosisLikelihood.Possible,
                ["no PodScheduled condition, and no FailedScheduling event"],
                "If it stays like this, the scheduler may not be running, or the pod asks for a schedulerName that nothing serves " +
                $"({pod.GetString("spec", "schedulerName") ?? "default-scheduler"})."));
            return;
        }

        facts.Add(new("the scheduler said", message));
        var (total, reasons) = ParseScheduler(message);
        if (total == 0)
        {
            causes.Add(new DiagnosisCause("no-nodes", "There are no nodes to run it on", DiagnosisLikelihood.Likely,
                ["0 nodes are available, out of 0"],
                "The cluster has no nodes it can use (all removed, or none ready to join). Add nodes, or check why they aren't joining."));
            return;
        }

        foreach (var reason in reasons.OrderByDescending(r => r.Nodes ?? int.MaxValue))
        {
            causes.Add(Explain(reason, total, input, asks));
        }

        if (input.Nodes is null)
        {
            gaps.Add("its nodes couldn't be listed, so what the scheduler said isn't checked against them");
        }
    }

    private static DiagnosisCause Explain(SchedulerReason reason, int? total, PendingInput input, Usage asks)
    {
        var text = reason.Text;
        var on = reason.Nodes is { } n ? $"{n} of the {total} node{(total == 1 ? "" : "s")}" : "the scheduler";
        var evidence = new List<string> { $"{on}: “{text}”" };

        if (Insufficient().Match(text) is { Success: true } insufficient)
        {
            var resource = insufficient.Groups["resource"].Value;
            evidence.AddRange(FreeEvidence(resource, input, asks));
            return new DiagnosisCause($"insufficient-{resource}", $"Not enough {Resource(resource)} free on {(reason.Nodes == total ? "any" : "those")} node{(reason.Nodes == 1 ? "" : "s")}",
                DiagnosisLikelihood.Likely, evidence,
                "Nodes are full by what pods ask for (their requests), not by what they use. Ask for less if it asks for more than it " +
                "uses (the Metrics tab shows its use); add nodes, or let a cluster autoscaler add them; or make room by moving or " +
                "scaling down other workloads.");
        }

        if (text.Contains("untolerated taint", StringComparison.Ordinal) || text.Contains("had taint", StringComparison.Ordinal))
        {
            var taint = TaintIn().Match(text) is { Success: true } t ? t.Groups["taint"].Value.Trim() : null;
            if (taint is not null && taint.StartsWith("node-role.kubernetes.io/control-plane", StringComparison.Ordinal))
            {
                evidence.Add("that's the control plane's own taint: it keeps workloads off those nodes on purpose");
            }

            return new DiagnosisCause("taint", taint is null ? "Nodes are tainted, and it doesn't tolerate them" : $"Nodes are tainted {{{taint}}}, and it doesn't tolerate that",
                reason.Nodes == total ? DiagnosisLikelihood.Likely : DiagnosisLikelihood.Possible, evidence,
                "A taint keeps pods off a node unless they tolerate it. If it's meant to run there (a GPU or dedicated pool), add a " +
                "matching toleration to the pod template; if not, it needs other nodes: the taint is doing its job.");
        }

        if (text.Contains("didn't match Pod's node affinity/selector", StringComparison.Ordinal) || text.Contains("node(s) didn't match node selector", StringComparison.Ordinal))
        {
            evidence.AddRange(SelectorEvidence(input));
            return new DiagnosisCause("node-selector", "No node matches its node selector or affinity", DiagnosisLikelihood.Likely, evidence,
                "Either label the nodes it's meant for (kubectl label node …), or fix the selector or affinity in the pod template: a " +
                "typo in a label or value, or nodes of that kind (a pool, a zone) that aren't there any more.");
        }

        if (text.Contains("anti-affinity", StringComparison.Ordinal))
        {
            if (input.Replicas is { } replicas && input.Nodes is { } nodes)
            {
                evidence.Add($"it wants {replicas} replicas, and there are {nodes.Count(n => !Cordoned(n))} nodes to put them on");
            }

            return new DiagnosisCause("anti-affinity", "Its anti-affinity rules leave no node for it", DiagnosisLikelihood.Likely, evidence,
                "A required anti-affinity (one replica per node, or per zone) can't place more replicas than there are nodes or zones. " +
                "Make it preferred rather than required, or add nodes, or run fewer replicas.");
        }

        if (text.Contains("pod affinity", StringComparison.Ordinal))
        {
            return new DiagnosisCause("pod-affinity", "Its pod affinity rules leave no node for it", DiagnosisLikelihood.Likely, evidence,
                "It must run next to pods (by their labels) that aren't on any node it can use, or aren't running at all. Check the " +
                "affinity's label selector and topology key, and that those pods are up.");
        }

        if (text.Contains("unbound immediate PersistentVolumeClaims", StringComparison.Ordinal) || text.Contains("didn't find available persistent volumes", StringComparison.Ordinal)
            || text.Contains("persistentvolumeclaim", StringComparison.OrdinalIgnoreCase))
        {
            evidence.AddRange(ClaimEvidence(input));
            return new DiagnosisCause("unbound-volume", "A volume it needs can't be bound", DiagnosisLikelihood.Likely, evidence,
                "The claim needs storage: its StorageClass must exist and be able to provision (a CSI driver that's installed and " +
                "working), or a PersistentVolume must match its size, access mode and class.");
        }

        if (text.Contains("volume node affinity conflict", StringComparison.Ordinal))
        {
            return new DiagnosisCause("volume-zone", "Its volume is in a zone where it can't run", DiagnosisLikelihood.Likely, evidence,
                "The volume it mounts can only be attached to nodes in its zone (or on its node, for local storage), and none there can " +
                "take the pod. Add capacity in that zone, or move the data; a StorageClass with volumeBindingMode WaitForFirstConsumer " +
                "picks the zone with the pod for new volumes.");
        }

        if (text.Contains("unschedulable", StringComparison.Ordinal))
        {
            return new DiagnosisCause("cordoned", "Nodes are cordoned", reason.Nodes == total ? DiagnosisLikelihood.Likely : DiagnosisLikelihood.Possible, evidence,
                "Cordoned nodes take no new pods (being drained, or under maintenance). Uncordon them when that's done.");
        }

        if (text.Contains("free ports", StringComparison.Ordinal))
        {
            return new DiagnosisCause("host-port", "The host port it wants is taken on every node", DiagnosisLikelihood.Likely, evidence,
                "A hostPort can be used by one pod per node. Drop the hostPort (a Service reaches it without one), or have no more " +
                "replicas than nodes.");
        }

        if (text.Contains("Too many pods", StringComparison.Ordinal))
        {
            return new DiagnosisCause("too-many-pods", "Nodes are at their limit of pods", DiagnosisLikelihood.Likely, evidence,
                "Each node runs at most so many pods (110 by default, fewer on some clouds, set by the network). Add nodes, or larger " +
                "ones where the limit is per size.");
        }

        if (text.Contains("not-ready", StringComparison.OrdinalIgnoreCase) || text.Contains("node(s) were not ready", StringComparison.Ordinal))
        {
            return new DiagnosisCause("nodes-not-ready", "Nodes aren't ready", DiagnosisLikelihood.Likely, evidence,
                "The nodes are there but not ready (their kubelet isn't reporting, or under pressure). The node's own conditions and " +
                "events say why.");
        }

        return new DiagnosisCause("scheduler-other", "The scheduler can't place it", DiagnosisLikelihood.Possible, evidence,
            "What the scheduler said (above) names the constraint; the pod template's affinity, tolerations, volumes and requests are " +
            "where to change it.");
    }

    // what it asks for against what's free on the node with the most of it
    private static IEnumerable<string> FreeEvidence(string resource, PendingInput input, Usage asks)
    {
        if (resource is not ("cpu" or "memory"))
        {
            yield break;
        }

        string Format(decimal v) => resource == "cpu" ? ResourceMetrics.FormatCpu(v) : ResourceMetrics.FormatMemory(v);
        var wanted = resource == "cpu" ? asks.Cpu : asks.Memory;
        if (wanted is { } w)
        {
            yield return $"it asks for {Format(w)} of {Resource(resource)}";
        }

        if (input.Nodes is not { } nodes || input.ScheduledPods is not { } pods)
        {
            yield break;
        }

        var free = nodes.Where(n => !Cordoned(n)).Select(n =>
        {
            var allocatable = ResourceMetrics.Allocatable(n);
            var used = pods.Where(p => p.GetString("spec", "nodeName") == n.Name && p.GetString("status", "phase") is not ("Succeeded" or "Failed"))
                .Aggregate(new Usage(0, 0), (sum, p) => sum + Requests(p));
            var have = resource == "cpu" ? allocatable.Cpu - used.Cpu : allocatable.Memory - used.Memory;
            var total = resource == "cpu" ? allocatable.Cpu : allocatable.Memory;
            return (Node: n.Name, Free: Math.Max(0, have ?? 0), Total: total ?? 0);
        }).OrderByDescending(x => x.Free).ToList();

        if (free.FirstOrDefault() is { Node: not null } most)
        {
            yield return $"the most free on any node: {Format(most.Free)} on {most.Node} (of {Format(most.Total)} it offers pods)";
        }

        if (wanted is { } want && free.Count > 0 && free.All(f => f.Total < want))
        {
            yield return $"no node is that big at all: it can't run here even on an empty node";
        }
    }

    // its node selector against the nodes' labels: which key or value nothing has
    private static IEnumerable<string> SelectorEvidence(PendingInput input)
    {
        var selector = input.Pod.Get("spec", "nodeSelector") is { ValueKind: JsonValueKind.Object } s
            ? s.EnumerateObject().Select(p => (p.Name, Value: p.Value.GetString() ?? "")).ToList()
            : [];
        if (selector.Count > 0)
        {
            yield return $"its nodeSelector: {string.Join(", ", selector.Select(p => $"{p.Name}={p.Value}"))}";
            if (input.Nodes is { } nodes)
            {
                foreach (var (key, value) in selector)
                {
                    var values = nodes.Select(n => n.Labels.GetValueOrDefault(key)).OfType<string>().Distinct().Order().ToList();
                    if (!values.Contains(value))
                    {
                        yield return values.Count == 0
                            ? $"no node has a {key} label"
                            : $"no node has {key}={value}; nodes have {string.Join(", ", values.Select(v => $"{key}={v}"))}";
                    }
                }
            }
        }

        if (input.Pod.Get("spec", "affinity", "nodeAffinity", "requiredDuringSchedulingIgnoredDuringExecution") is { ValueKind: JsonValueKind.Object })
        {
            yield return "it has a required node affinity too (in its spec)";
        }
    }

    private static IEnumerable<string> ClaimEvidence(PendingInput input)
    {
        foreach (var (name, claim) in input.Claims)
        {
            if (claim is null)
            {
                yield return $"the claim {name} doesn't exist";
                continue;
            }

            var phase = claim.GetString("status", "phase") ?? "Pending";
            var cls = claim.GetString("spec", "storageClassName");
            yield return $"the claim {name} is {phase}{(cls is null ? " with no StorageClass (so the cluster's default, if it has one)" : $", StorageClass {cls}")}";
            if (cls is not null && input.StorageClasses.TryGetValue(cls, out var sc))
            {
                yield return sc is null
                    ? $"there's no StorageClass {cls}"
                    : $"{cls} provisions with {sc.GetString("provisioner") ?? "?"}{(sc.GetString("volumeBindingMode") == "WaitForFirstConsumer" ? ", once a pod is scheduled" : "")}";
            }
        }
    }

    // ---------- scheduled, but not starting ----------

    private static void NotStarting(PendingInput input, List<DiagnosisCause> causes, List<InsightEvidence> facts)
    {
        var pod = input.Pod;

        // configuration it can't find, or an image it can't pull, as the containers' waiting reasons say
        foreach (var (status, init) in pod.GetArray("status", "initContainerStatuses").Select(s => (s, true))
                     .Concat(pod.GetArray("status", "containerStatuses").Select(s => (s, false))))
        {
            var name = OomDiagnoser.Str(status, "name") ?? "?";
            var waiting = status.TryGetProperty("state", out var state) && state.TryGetProperty("waiting", out var w) ? w : default;
            var reason = waiting.ValueKind == JsonValueKind.Object ? OomDiagnoser.Str(waiting, "reason") : null;
            var message = waiting.ValueKind == JsonValueKind.Object ? OomDiagnoser.Str(waiting, "message") : null;

            switch (reason)
            {
                case "CreateContainerConfigError":
                    causes.Add(new DiagnosisCause("config-error", $"Configuration {name} needs can't be found", DiagnosisLikelihood.Likely,
                        [$"{name}: “{message ?? reason}”"],
                        "A ConfigMap or Secret it reads (env, envFrom) doesn't exist in its namespace, or hasn't the key it names. Create it, " +
                        "fix the name, or mark the reference optional if it can run without.")
                    { Container = name });
                    continue;

                case "ErrImagePull" or "ImagePullBackOff" or "InvalidImageName":
                    causes.Add(new DiagnosisCause("image-pull", $"{name}'s image can't be pulled", DiagnosisLikelihood.Likely,
                        [$"{name}: {reason}{(message is null ? "" : $": “{message}”")}"],
                        "Check the image name and tag exist in the registry. A private registry needs an imagePullSecret (in the pod, or its " +
                        "ServiceAccount) with credentials that work; \"toomanyrequests\" is a registry's rate limit.")
                    { Container = name });
                    continue;

                case "CrashLoopBackOff" when init:
                    causes.Add(new DiagnosisCause("init-crashing", $"Its init container {name} keeps crashing", DiagnosisLikelihood.Likely,
                        [$"{name} must finish before the app starts, and it fails instead"],
                        "The crash diagnosis goes into why it fails.")
                    { Container = name, Actions = DiagnosisAction.CrashDiagnosis });
                    continue;
            }

            if (init && status.TryGetProperty("state", out var s) && s.TryGetProperty("running", out var running)
                && OomDiagnoser.Time(running, "startedAt") is { } started)
            {
                causes.Add(new DiagnosisCause("init-running", $"It's waiting for its init container {name} to finish", DiagnosisLikelihood.Likely,
                    [$"{name} has been running for {OomHistoryReader.Ago(input.Now - started)}"],
                    "Init containers run to completion, one at a time, before the app starts. One that waits for something (a database, " +
                    "a Service, a file) waits until that's there: its logs say what it's waiting for.")
                { Container = name, Actions = DiagnosisAction.Logs });
            }
        }

        // volumes it can't mount, and a network it can't get: the kubelet's events say
        foreach (var e in input.PodEvents.Where(e => e.Reason is "FailedMount" or "FailedAttachVolume").OrderByDescending(e => e.LastSeen).Take(1))
        {
            var missing = MissingObject().Match(e.Message ?? "");
            causes.Add(new DiagnosisCause("mount", missing.Success
                    ? $"A volume it mounts is missing: {missing.Groups["kind"].Value} {missing.Groups["name"].Value}"
                    : "A volume it mounts can't be set up",
                DiagnosisLikelihood.Likely,
                [$"{e.Reason}{(e.Count > 1 ? $" ×{e.Count}" : "")}: “{e.Message}”"],
                missing.Success
                    ? $"Create the {missing.Groups["kind"].Value} {missing.Groups["name"].Value} in its namespace (or fix the name in the pod template), or make the volume optional if it can run without it."
                    : "The volume's storage can't be attached or mounted: a disk still attached to another node, a CSI driver that isn't " +
                      "running, or a timeout. The events say which."));
        }

        if (input.PodEvents.FirstOrDefault(e => e.Reason == "FailedCreatePodSandBox") is { } sandbox)
        {
            causes.Add(new DiagnosisCause("sandbox", "Its pod's network can't be set up", DiagnosisLikelihood.Likely,
                [$"FailedCreatePodSandBox: “{sandbox.Message}”"],
                "The node's network plugin (CNI) couldn't give it an address: out of IPs in the node's range, or the plugin isn't " +
                "running on that node. Its pods (in kube-system) and logs say more."));
        }
    }

    // ---------- reading it from the cluster ----------

    /// <summary>Gathers what <see cref="Analyze"/> looks at (each read on its own: one that fails becomes a gap) and judges it.</summary>
    public static async Task<PendingDiagnosis> DiagnoseAsync(IKubeApi api, DiscoveryResult discovery, KubeObject pod, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var gaps = new List<string>();
        var ns = Uri.EscapeDataString(pod.Namespace ?? "default");

        async Task<JsonElement?> Read(string path, string what)
        {
            try
            {
                return await api.GetAsync(path, cancellationToken);
            }
            catch (KubeApiException e)
            {
                gaps.Add(e.IsDenied ? $"no permission to read {what}" : $"couldn't read {what}: {e.Message}");
                return null;
            }
        }

        static IReadOnlyList<KubeObject>? Items(JsonElement? list, string kind) =>
            list is { } l && l.TryGetProperty("items", out var items) ? items.EnumerateArray().Select(i => new KubeObject(i.Clone(), kind, "v1")).ToList() : null;

        if (await Read($"/api/v1/namespaces/{ns}/pods/{Uri.EscapeDataString(pod.Name)}", "the pod") is { } fresh)
        {
            pod = new KubeObject(fresh, "Pod", "v1");
        }

        var events = OomDiagnoser.Events(await Read($"/api/v1/namespaces/{ns}/events?fieldSelector={Uri.EscapeDataString($"involvedObject.name={pod.Name}")}&limit=200", "the pod's events"));

        IReadOnlyList<KubeObject>? nodes = null, scheduledPods = null;
        var claims = new Dictionary<string, KubeObject?>();
        var classes = new Dictionary<string, KubeObject?>();
        int? replicas = null;

        if (pod.GetString("spec", "nodeName") is not { Length: > 0 })
        {
            nodes = Items(await Read("/api/v1/nodes", "the nodes"), "Node");
            if (nodes is not null)
            {
                scheduledPods = Items(await Read($"/api/v1/pods?fieldSelector={Uri.EscapeDataString("spec.nodeName!=,status.phase!=Succeeded,status.phase!=Failed")}&limit=5000",
                    "the pods on the nodes (for what's free on each)"), "Pod");
            }

            foreach (var claim in pod.GetArray("spec", "volumes")
                         .Select(v => v.TryGetProperty("persistentVolumeClaim", out var pvc) ? OomDiagnoser.Str(pvc, "claimName") : null).OfType<string>().Distinct())
            {
                try
                {
                    claims[claim] = new KubeObject(await api.GetAsync($"/api/v1/namespaces/{ns}/persistentvolumeclaims/{Uri.EscapeDataString(claim)}", cancellationToken),
                        "PersistentVolumeClaim", "v1");
                }
                catch (KubeApiException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    claims[claim] = null;
                }
                catch (KubeApiException e)
                {
                    gaps.Add(e.IsDenied ? "no permission to read its volume claims" : $"couldn't read the claim {claim}: {e.Message}");
                }
            }

            foreach (var cls in claims.Values.OfType<KubeObject>().Select(c => c.GetString("spec", "storageClassName")).OfType<string>().Distinct())
            {
                try
                {
                    classes[cls] = new KubeObject(await api.GetAsync($"/apis/storage.k8s.io/v1/storageclasses/{Uri.EscapeDataString(cls)}", cancellationToken), "StorageClass", "storage.k8s.io/v1");
                }
                catch (KubeApiException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    classes[cls] = null;
                }
                catch (KubeApiException)
                {
                    // not allowed to read StorageClasses: the claim's own state still says something
                }
            }

            // replicas, for anti-affinity: its Deployment's (through the ReplicaSet) or StatefulSet's
            var controllers = await OomDiagnoser.ControllersAsync(api, discovery, pod, cancellationToken);
            replicas = controllers.LastOrDefault() is { } top && top.GetInt64("spec", "replicas") is { } r ? (int)r : null;
        }

        return Analyze(new PendingInput(pod, now)
        {
            PodEvents = events, Nodes = nodes, ScheduledPods = scheduledPods, Claims = claims, StorageClasses = classes, Replicas = replicas, Gaps = gaps
        });
    }

    // ---------- helpers ----------

    /// <summary>What the scheduler counts for a pod: its containers' requests (one not set counts as nothing), or its largest init container's, whichever is more.</summary>
    public static Usage Requests(KubeObject pod)
    {
        static Usage Sum(IEnumerable<JsonElement> containers) => containers
            .Select(c => c.TryGetProperty("resources", out var r) && r.TryGetProperty("requests", out var q)
                ? new Usage(ResourceMetrics.Parse(OomDiagnoser.Str(q, "cpu")) ?? 0, ResourceMetrics.Parse(OomDiagnoser.Str(q, "memory")) ?? 0)
                : new Usage(0, 0))
            .Aggregate(new Usage(0, 0), (a, b) => a + b);

        var app = Sum(pod.GetArray("spec", "containers"));
        var init = pod.GetArray("spec", "initContainers").Select(c => Sum([c])).ToList();
        return new Usage(
            Math.Max(app.Cpu ?? 0, init.Count > 0 ? init.Max(i => i.Cpu ?? 0) : 0),
            Math.Max(app.Memory ?? 0, init.Count > 0 ? init.Max(i => i.Memory ?? 0) : 0));
    }

    private static bool Cordoned(KubeObject node) => node.Get("spec", "unschedulable") is { ValueKind: JsonValueKind.True };

    private static string Resource(string name) => name switch
    {
        "cpu" => "CPU",
        "memory" => "memory",
        "ephemeral-storage" => "local disk (ephemeral storage)",
        "pods" => "pod slots",
        _ => name
    };

    // "0/3 nodes are available": none of three (the first number is how many can take it, the second how many there
    // are). The reasons end at the first ". " (newer schedulers add "no new claims to deallocate," and more before
    // "preemption:"); a reason itself has dots (a taint's key) but never one followed by a space
    [GeneratedRegex(@"\d+/(?<total>\d+) nodes are available:(?<reasons>.*?)(?:\.(?:\s|$)|,?\s*preemption:|$)", RegexOptions.Singleline)]
    private static partial Regex SchedulerMessage();

    // reasons are separated by ", " before a count ("1 node(s) had…, 2 Insufficient memory"), or before an uncounted one
    [GeneratedRegex(@",\s+(?=\d+ |pod has|node\(s\))")]
    private static partial Regex ReasonSplit();

    [GeneratedRegex(@"^(?<n>\d+)\s+(?<text>.+)$")]
    private static partial Regex CountedReason();

    // "memory", "nvidia.com/gpu": dots inside a name, not one ending it
    [GeneratedRegex(@"^Insufficient (?<resource>[\w/-]+(?:\.[\w/-]+)*)")]
    private static partial Regex Insufficient();

    [GeneratedRegex(@"taint \{(?<taint>[^}]*)\}")]
    private static partial Regex TaintIn();

    [GeneratedRegex(@"(?<kind>configmap|secret|persistentvolumeclaim)s? ""(?<name>[^""]+)"" not found", RegexOptions.IgnoreCase)]
    private static partial Regex MissingObject();
}
