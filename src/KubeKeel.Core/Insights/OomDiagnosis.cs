using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using KubeKeel.Api;
using KubeKeel.Metrics;
using KubeKeel.Resources;

namespace KubeKeel.Insights;

public enum OomLikelihood { Likely, Possible }

/// <summary>What the app can do about a cause, besides explaining it.</summary>
[Flags]
public enum OomAction
{
    None = 0,

    /// <summary>The oom-killed rule's fix: a new memory limit on the workload's pod template.</summary>
    RaiseLimit = 1,

    /// <summary>The pod's Diagnostics tab (a heap dump), for a runtime it has a recipe for.</summary>
    HeapDump = 2
}

/// <summary>A likely (or possible) reason a container was killed for memory, with what it's based on and what to do.</summary>
public sealed record OomCause(string Id, string Title, OomLikelihood Likelihood, IReadOnlyList<string> Evidence, string Fix)
{
    public OomAction Actions { get; init; }
}

public enum OomRuntime { Unknown, Java, DotNet, Node, Go, Python }

/// <param name="Facts">What it was based on, as label and value (limit, request, QoS class, node, replicas...).</param>
/// <param name="Gaps">What couldn't be read (nodes not allowed, no metrics-server), so the causes may miss something.</param>
public sealed record OomDiagnosis(
    KubeObject Pod,
    string Container,
    bool InitContainer,
    OomRuntime Runtime,
    IReadOnlyList<InsightEvidence> Facts,
    IReadOnlyList<OomCause> Causes,
    IReadOnlyList<ClusterEvent> Events,
    IReadOnlyList<string> Gaps)
{
    /// <summary>What runs the pod, read from the cluster (its ReplicaSet, that one's Deployment): where a new limit goes.</summary>
    public IReadOnlyList<KubeObject> Controllers { get; init; } = [];

    /// <summary>Its memory over time from Prometheus, and what it shows; null when there's none to read.</summary>
    public OomHistory? History { get; init; }

    /// <summary>The container's memory limit, if it has one.</summary>
    public decimal? Limit { get; init; }
}

/// <summary>Everything the diagnosis looks at, gathered first (<see cref="OomDiagnoser.DiagnoseAsync"/>) so judging it is a pure function.</summary>
/// <param name="Siblings">The other pods of the same controller (same ReplicaSet, StatefulSet...); null when they couldn't be listed.</param>
public sealed record OomInput(KubeObject Pod, string Container, DateTimeOffset Now)
{
    public KubeObject? PodMetrics { get; init; }
    public KubeObject? Node { get; init; }
    public IReadOnlyList<KubeObject>? Siblings { get; init; }
    public IReadOnlyList<ClusterEvent> PodEvents { get; init; } = [];
    public IReadOnlyList<ClusterEvent> NodeEvents { get; init; } = [];
    public IReadOnlyList<string> Gaps { get; init; } = [];

    /// <summary>Its memory over time (Prometheus), when there is some.</summary>
    public OomHistory? History { get; init; }
}

/// <summary>
/// "Why was this container killed for memory?" The oom-killed rule says that it was; this works out which of the usual
/// reasons fits, from what the cluster can say now (no history): whose memory ran out (the container's limit or the
/// node's), which container (a sidecar's or the app's), how the runtime sizes its heap against the limit, whether
/// every replica is killed or just this one, and how close to the limit it is again. Each cause says what it's based
/// on; when nothing points anywhere it says so rather than guess.
/// </summary>
public static partial class OomDiagnoser
{
    /// <summary>Back above this share of its limit since the restart: near the limit again.</summary>
    public const decimal NearLimit = 0.8m;

    /// <summary>A runtime heap setting at or above this share of the limit leaves no room for the rest.</summary>
    public const decimal HeapTooClose = 0.9m;

    private const int MaxEvents = 15;

    /// <summary>Sidecars put in by something else (a mesh, an agent): their limits are set there, not in the template.</summary>
    private static readonly string[] InjectedSidecars =
        ["istio-proxy", "linkerd-proxy", "envoy", "vault-agent", "consul-dataplane", "datadog-agent", "dapr", "aws-otel", "otc-container"];

    private static readonly string[] HelperNames = ["proxy", "sidecar", "fluent", "logger", "log-", "agent", "exporter", "otel", "collector", "cloud-sql", "cloudsql"];

    /// <summary>Containers (and init containers) whose last run, or current state, ended OOMKilled.</summary>
    public static IReadOnlyList<(string Name, bool Init)> KilledContainers(KubeObject pod) =>
        pod.GetArray("status", "containerStatuses").Select(s => (Status: s, Init: false))
            .Concat(pod.GetArray("status", "initContainerStatuses").Select(s => (Status: s, Init: true)))
            .Where(s => LastTermination(s.Status) is { } t && Str(t, "reason") == "OOMKilled" && Str(s.Status, "name") is not null)
            .Select(s => (Str(s.Status, "name")!, s.Init))
            .ToList();

    public static OomDiagnosis Analyze(OomInput input)
    {
        var pod = input.Pod;
        var init = pod.GetArray("spec", "initContainers").Any(c => Str(c, "name") == input.Container);
        var spec = pod.GetArray("spec", init ? "initContainers" : "containers").FirstOrDefault(c => Str(c, "name") == input.Container);
        var status = pod.GetArray("status", init ? "initContainerStatuses" : "containerStatuses").FirstOrDefault(s => Str(s, "name") == input.Container);
        var killed = status.ValueKind == JsonValueKind.Object ? LastTermination(status) : null;

        var limit = Memory(spec, "limits");
        var request = Memory(spec, "requests");
        var used = init ? null : ResourceMetrics.Containers(pod, input.PodMetrics).FirstOrDefault(c => c.Container == input.Container)?.Used?.Memory;
        var runningSince = status.ValueKind == JsonValueKind.Object && status.TryGetProperty("state", out var state) && state.TryGetProperty("running", out var running)
            ? Time(running, "startedAt")
            : null;
        var qos = pod.GetString("status", "qosClass");
        var env = Env.Read(spec);
        var runtime = RuntimeOf(spec, env);
        var gaps = input.Gaps.ToList();
        gaps.AddRange(env.Unread.Select(e => $"{e} comes from a ConfigMap or Secret, which isn't read here"));

        var facts = new List<InsightEvidence>
        {
            new("memory limit", limit is { } l ? ResourceMetrics.FormatMemory(l) : "none"),
            new("memory request", request is { } r ? ResourceMetrics.FormatMemory(r) : "none"),
        };
        if (used is { } u)
        {
            facts.Add(new("using now", $"{ResourceMetrics.FormatMemory(u)}{(limit is > 0 ? $" ({Percent(u / limit.Value)} of the limit)" : "")}"));
        }

        if (killed is { } k && Time(k, "finishedAt") is { } at)
        {
            facts.Add(new("last killed", $"{Ago(input.Now - at)} ago"));
        }

        if (status.ValueKind == JsonValueKind.Object && status.TryGetProperty("restartCount", out var restarts))
        {
            facts.Add(new("restarts", restarts.GetRawText()));
        }

        if (qos is not null)
        {
            facts.Add(new("QoS class", qos));
        }

        if (runtime != OomRuntime.Unknown)
        {
            facts.Add(new("runtime", RuntimeName(runtime)));
        }

        var causes = new List<OomCause>();
        Sidecar(input, spec, init, causes);
        NodeRanOut(input, limit, request, qos, causes, facts);
        Heap(runtime, env, spec, limit, causes);
        Replicas(input, limit, used, runningSince, causes, facts, gaps);
        if (input.History is { } history)
        {
            FromHistory(history, causes, facts, gaps);
        }

        var events = input.PodEvents.Concat(input.NodeEvents)
            .Where(e => e.IsWarning || e.Reason is "OOMKilling" or "SystemOOM" or "Evicted")
            .OrderByDescending(e => e.LastSeen)
            .Take(MaxEvents)
            .ToList();

        return new OomDiagnosis(pod, input.Container, init, runtime, facts,
            causes.OrderBy(c => c.Likelihood).ToList(), events, gaps) { History = input.History, Limit = limit };
    }

    // ---------- memory over time ----------

    // What the history shows replaces the guesses made from the moment ("needs more, or leaks", "a spike"): those were
    // only ever standing in for it. When it doesn't settle anything they stay, and it says why.
    private static void FromHistory(OomHistory history, List<OomCause> causes, List<InsightEvidence> facts, List<string> gaps)
    {
        facts.Add(new("memory history", $"the last {OomHistoryReader.Ago(history.Range)} from Prometheus{(history.PodLevel ? " (the whole pod's: this runtime reports no more)" : "")}"));
        if (history.Restarts > 0)
        {
            facts.Add(new("restarts in that time", history.Restarts.ToString(CultureInfo.InvariantCulture)));
        }

        OomCause? cause = history.Pattern switch
        {
            MemoryPattern.NeedsMore => new OomCause("limit-too-low", "Its limit is too low for its work", OomLikelihood.Likely, history.Evidence,
                $"Raise the limit to about {history.SuggestedLimit} (a quarter above what it was killed at), and its request to near where it settles, so the " +
                "scheduler places it where that fits.")
            { Actions = OomAction.RaiseLimit },

            MemoryPattern.Leak => new OomCause("leak", "It leaks: memory climbs from every start until it's killed", OomLikelihood.Likely, history.Evidence,
                "A bigger limit only puts the next kill off. Take a heap dump while it's high (well into a run) and compare it with one taken soon " +
                "after a start: what grows between the two is what leaks. Raising the limit meanwhile buys time between kills.")
            { Actions = OomAction.HeapDump | OomAction.RaiseLimit },

            MemoryPattern.Spike => new OomCause("spike", "Spikes: it's killed by sudden needs, not its usual use", OomLikelihood.Likely, history.Evidence,
                "Something occasional needs far more than usual: a large request or upload, a report, a cache rebuild, a batch. Its previous " +
                "run's logs end where it was killed. Bound that work (stream it, page it), or raise the limit enough to cover it.")
            { Actions = OomAction.RaiseLimit },

            MemoryPattern.AtStart => new OomCause("at-start", "It runs out as it starts", OomLikelihood.Likely, history.Evidence,
                "It needs more than its limit just to start: loading a big file or cache, warming up, or a runtime sizing itself past the limit. " +
                "Raise the limit well above what it has now (or change what it loads at start), then see where it settles.")
            { Actions = OomAction.RaiseLimit },

            _ => null
        };

        if (cause is null)
        {
            gaps.Add($"its memory history doesn't settle whether it leaks or needs more: {string.Join("; ", history.Evidence)}");
            return;
        }

        causes.RemoveAll(c => c.Id is "needs-more" or "spike");
        causes.Add(cause);
    }

    // ---------- which container ----------

    private static void Sidecar(OomInput input, JsonElement spec, bool init, List<OomCause> causes)
    {
        var name = input.Container;
        if (init)
        {
            causes.Add(new OomCause("init-container", $"It's an init container, {name}, that runs out", OomLikelihood.Likely,
                ["init containers run before the app starts, one at a time"],
                "Raise its own limit, under initContainers in the workload's pod template (or change what it does: a migration or " +
                "download that loads everything at once)."));
            return;
        }

        var containers = input.Pod.GetArray("spec", "containers").Select(c => Str(c, "name")).OfType<string>().ToList();
        if (containers.Count < 2)
        {
            return;
        }

        var image = Str(spec, "image") ?? "";
        if (InjectedSidecars.Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase) || image.Contains(s, StringComparison.OrdinalIgnoreCase)))
        {
            causes.Add(new OomCause("injected-sidecar", $"It's the injected sidecar {name}, not the app", OomLikelihood.Likely,
                [$"{name} ({image}) is added by a service mesh or agent"],
                "Its memory limit is set by whatever injects it (a service mesh annotation such as sidecar.istio.io/proxyMemoryLimit, " +
                "or the mesh's own settings), not in your Deployment. Raise it there."));
        }
        else if (containers.IndexOf(name) > 0 && HelperNames.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase)))
        {
            causes.Add(new OomCause("helper-container", $"It's {name}, a helper next to the app, that runs out", OomLikelihood.Possible,
                [$"{name} isn't the pod's first container ({containers[0]} is)"],
                "Raise that container's limit, not the app's. Log shippers and proxies grow with how much passes through them.")
            { Actions = OomAction.RaiseLimit });
        }
    }

    // ---------- whose memory: the container's limit or the node's ----------

    private static void NodeRanOut(OomInput input, decimal? limit, decimal? request, string? qos, List<OomCause> causes, List<InsightEvidence> facts)
    {
        var nodeName = input.Pod.GetString("spec", "nodeName");
        var pressure = input.Node is { } node && node.GetArray("status", "conditions")
            .Any(c => Str(c, "type") == "MemoryPressure" && Str(c, "status") == "True");
        var nodeSignals = input.NodeEvents
            .Where(e => e.Reason is "SystemOOM" or "EvictionThresholdMet" or "NodeHasInsufficientMemory" or "OOMKilling")
            .ToList();

        if (nodeName is not null)
        {
            facts.Add(new("node", input.Node is null ? nodeName : $"{nodeName}{(pressure ? " (memory pressure now)" : "")}"));
        }

        var evidence = new List<string>();
        if (pressure)
        {
            evidence.Add($"{nodeName} reports MemoryPressure now");
        }

        evidence.AddRange(nodeSignals.Take(3).Select(e => $"{e.Reason} on {nodeName}{(e.LastSeen is { } t ? $", {Ago(input.Now - t)} ago" : "")}: {e.Message}"));

        if (limit is null)
        {
            causes.Add(new OomCause("node-out-of-memory", "The node ran out of memory (the container has no limit)", OomLikelihood.Likely,
                ["no memory limit: there's no limit of its own to go over, so it was the node's memory that ran out", .. evidence],
                "Give it a memory limit, so that it's this container that's stopped when it grows rather than whichever the kernel picks, " +
                "and a request near what it really uses, so the scheduler doesn't put more on the node than fits.")
            { Actions = OomAction.RaiseLimit });
            return;
        }

        if (evidence.Count == 0)
        {
            return;
        }

        if (qos != "Guaranteed" && request is { } r && r > 0 && limit / r >= 2)
        {
            evidence.Add($"its request ({ResourceMetrics.FormatMemory(r)}) is well below its limit ({ResourceMetrics.FormatMemory(limit.Value)}): " +
                         "the scheduler only counted the request when it placed it");
        }

        causes.Add(new OomCause("node-short", "The node was short of memory too", qos == "Guaranteed" ? OomLikelihood.Possible : OomLikelihood.Likely,
            evidence,
            "When a node runs low, the kernel kills the containers using most beyond their request first. Set requests near real use " +
            "(so the scheduler doesn't overfill the node), make important ones Guaranteed (request equal to limit), and look at what else " +
            "runs on that node."));
    }

    // ---------- the runtime's heap against the limit ----------

    private static void Heap(OomRuntime runtime, Env env, JsonElement spec, decimal? limit, List<OomCause> causes)
    {
        if (limit is not { } lim || lim <= 0)
        {
            return;
        }

        string Share(decimal bytes) => $"{ResourceMetrics.FormatMemory(bytes)}, {Percent(bytes / lim)} of the {ResourceMetrics.FormatMemory(lim)} limit";

        switch (runtime)
        {
            case OomRuntime.Java:
            {
                var options = string.Join(' ', new[] { "JAVA_OPTS", "JAVA_TOOL_OPTIONS", "JDK_JAVA_OPTIONS", "_JAVA_OPTIONS" }
                    .Select(env.Value).OfType<string>().Concat(Command(spec)));
                if (options.Contains("-XX:-UseContainerSupport", StringComparison.Ordinal))
                {
                    causes.Add(new OomCause("java-no-container-support", "Java is told to ignore the container's limit", OomLikelihood.Likely,
                        ["-XX:-UseContainerSupport is set: the JVM sizes itself from the node's memory"],
                        "Remove -XX:-UseContainerSupport, so the JVM sizes its heap from the container's limit."));
                }
                else if (JavaXmx().Match(options) is { Success: true } xmx && JavaSize(xmx.Groups[1].Value, xmx.Groups[2].Value) is { } heap && heap >= lim * HeapTooClose)
                {
                    causes.Add(new OomCause("java-heap-too-big", "Java's heap may grow as big as the limit", OomLikelihood.Likely,
                        [$"-Xmx{xmx.Groups[1].Value}{xmx.Groups[2].Value}: the heap alone may use {Share(heap)}"],
                        "The JVM needs memory beyond the heap (metaspace, threads, buffers). Set -Xmx to about 75% of the limit, or drop it " +
                        "and use -XX:MaxRAMPercentage=75 so it follows the limit."));
                }
                else if (JavaRamPercent().Match(options) is { Success: true } pct && decimal.TryParse(pct.Groups[1].Value, CultureInfo.InvariantCulture, out var p) && p > 85)
                {
                    causes.Add(new OomCause("java-heap-too-big", "Java's heap may take almost all of the limit", OomLikelihood.Likely,
                        [$"-XX:MaxRAMPercentage={pct.Groups[1].Value}: the heap may use {Share(lim * p / 100)}"],
                        "Leave room beyond the heap (metaspace, threads, buffers): -XX:MaxRAMPercentage=75 is a safer start."));
                }
                else if (!options.Contains("-Xmx", StringComparison.Ordinal) && !options.Contains("MaxRAMPercentage", StringComparison.Ordinal))
                {
                    causes.Add(new OomCause("java-native", "Memory outside Java's heap", OomLikelihood.Possible,
                        ["no -Xmx or MaxRAMPercentage: the JVM caps its heap at a quarter of the limit, so the heap alone rarely gets it killed"],
                        "Native memory (threads, direct buffers, a native library) is the usual suspect. -XX:NativeMemoryTracking=summary and " +
                        "jcmd VM.native_memory show where it goes; a heap dump rules the heap in or out.")
                    { Actions = OomAction.HeapDump });
                }

                break;
            }

            case OomRuntime.DotNet:
                if (Hex(env.Value("DOTNET_GCHeapHardLimit")) is { } hard && hard >= lim * HeapTooClose)
                {
                    causes.Add(new OomCause("dotnet-heap-too-big", ".NET's GC heap may grow as big as the limit", OomLikelihood.Likely,
                        [$"DOTNET_GCHeapHardLimit lets the GC heap use {Share(hard)}"],
                        "Leave room beyond the GC heap: remove DOTNET_GCHeapHardLimit (the default is 75% of the limit) or set it lower. " +
                        "Its value is in hexadecimal bytes."));
                }
                else if (Hex(env.Value("DOTNET_GCHeapHardLimitPercent")) is { } percent && percent > 90)
                {
                    causes.Add(new OomCause("dotnet-heap-too-big", ".NET's GC heap may take almost all of the limit", OomLikelihood.Likely,
                        [$"DOTNET_GCHeapHardLimitPercent={env.Value("DOTNET_GCHeapHardLimitPercent")} ({percent:0}%; the value is hexadecimal)"],
                        "Leave room beyond the GC heap: 75% (0x4B) is the default."));
                }
                else if (env.Value("DOTNET_gcServer") is "1" or "true")
                {
                    causes.Add(new OomCause("dotnet-server-gc", ".NET's server GC with a tight limit", OomLikelihood.Possible,
                        ["DOTNET_gcServer=1: a heap per CPU the container may use, each of which grows before it's collected"],
                        "With a small limit, workstation GC (DOTNET_gcServer=0) or fewer heaps (DOTNET_GCHeapCount) use much less, or " +
                        "DOTNET_GCConserveMemory trades some speed for memory.")
                    { Actions = OomAction.HeapDump });
                }

                break;

            case OomRuntime.Node:
            {
                var options = string.Join(' ', new[] { env.Value("NODE_OPTIONS") }.OfType<string>().Concat(Command(spec)));
                if (NodeOldSpace().Match(options) is { Success: true } m && decimal.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var mib)
                    && mib * 1024 * 1024 is var heap && heap >= lim * HeapTooClose)
                {
                    causes.Add(new OomCause("node-heap-too-big", "Node.js's heap may grow as big as the limit", OomLikelihood.Likely,
                        [$"--max-old-space-size={m.Groups[1].Value}: the old space alone may use {Share(heap)}"],
                        "Set --max-old-space-size to about 75% of the limit (in MiB), leaving room for buffers and the rest."));
                }

                break;
            }

            case OomRuntime.Go:
                if (GoSize(env.Value("GOMEMLIMIT")) is { } goLimit && goLimit >= lim)
                {
                    causes.Add(new OomCause("go-memlimit-too-big", "Go's memory limit is at or above the container's", OomLikelihood.Likely,
                        [$"GOMEMLIMIT={env.Value("GOMEMLIMIT")}: {Share(goLimit)}"],
                        "Set GOMEMLIMIT a little below the container's limit (about 90%) so the GC works harder before the kernel steps in."));
                }

                break;
        }
    }

    // ---------- this replica or all of them, and how near the limit it is again ----------

    private static void Replicas(OomInput input, decimal? limit, decimal? used, DateTimeOffset? runningSince, List<OomCause> causes,
        List<InsightEvidence> facts, List<string> gaps)
    {
        var evidence = new List<string>();
        var share = used is { } u && limit is > 0 ? u / limit.Value : (decimal?)null;
        if (share is { } s && s >= NearLimit)
        {
            evidence.Add($"it's using {Percent(s)} of its limit again{(runningSince is { } since ? $", {Ago(input.Now - since)} after it was restarted" : "")}");
        }

        var allKilled = false;
        var onlyThis = false;
        if (input.Siblings is { } all)
        {
            // the same controller's pods only (an older ReplicaSet's run a different spec)
            var uid = ControllerUid(input.Pod);
            var siblings = all.Where(p => p.Name != input.Pod.Name && ControllerUid(p) == uid).ToList();
            var total = siblings.Count + 1;
            var killed = 1 + siblings.Count(p => KilledContainers(p).Any(c => c.Name == input.Container));
            facts.Add(new("replicas killed for memory", $"{killed} of {total}"));
            if (total >= 2)
            {
                allKilled = killed == total;
                onlyThis = killed == 1;
                if (killed > 1)
                {
                    evidence.Add(allKilled ? $"every replica ({total}) has been killed for memory" : $"{killed} of {total} replicas have been killed for memory");
                }
            }
            else
            {
                gaps.Add("it's the only replica, so there's none to compare it with");
            }
        }

        if (evidence.Count > 0)
        {
            causes.Add(new OomCause("needs-more", "It needs more than its limit, or it leaks", allKilled || share >= NearLimit ? OomLikelihood.Likely : OomLikelihood.Possible,
                evidence,
                "Which of the two shows in its memory over time (the Metrics tab): rising to a level and staying there means the limit is " +
                "too low for its work, so raise it to that level plus headroom. Climbing steadily from every restart until it's killed is a " +
                "leak, which a bigger limit only delays: take a heap dump while it's high.")
            { Actions = OomAction.RaiseLimit | OomAction.HeapDump });
        }

        if (onlyThis)
        {
            causes.Add(new OomCause("one-replica", "Only this replica: something it alone was doing", OomLikelihood.Possible,
                ["the other replicas, running the same spec, haven't been killed"],
                "Look at what it handled just before it was killed: a large request or upload, a batch job, a busier partition or queue. Its " +
                "previous run's logs (Logs, previous) end where it was killed."));
        }
        else if (share is { } low && low < 0.5m && runningSince is { } started && input.Now - started > TimeSpan.FromHours(1) && !allKilled)
        {
            causes.Add(new OomCause("spike", "A spike, not its usual use", OomLikelihood.Possible,
                [$"it's been using {Percent(low)} of its limit for {Ago(input.Now - started)} since its restart"],
                "Something occasional needs much more memory than usual (a big request, a report, a cache rebuild). Bound that work, or " +
                "raise the limit to cover it.")
            { Actions = OomAction.RaiseLimit });
        }
    }

    // ---------- reading it from the cluster ----------

    /// <summary>Gathers what <see cref="Analyze"/> looks at (each read on its own: one that fails becomes a gap) and judges it.</summary>
    /// <param name="prometheus">The cluster's Prometheus, for its memory over time; null when there's none.</param>
    public static async Task<OomDiagnosis> DiagnoseAsync(IKubeApi api, DiscoveryResult discovery, KubeObject pod, string container, DateTimeOffset now,
        PrometheusEndpoint? prometheus = null, CancellationToken cancellationToken = default)
    {
        var gaps = new List<string>();
        var ns = pod.Namespace ?? "default";
        var escapedNs = Uri.EscapeDataString(ns);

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

        // as it is now (the finding may be from an older scan)
        if (await Read($"/api/v1/namespaces/{escapedNs}/pods/{Uri.EscapeDataString(pod.Name)}", "the pod") is { } fresh)
        {
            pod = new KubeObject(fresh, "Pod", "v1");
        }

        IReadOnlyList<KubeObject>? siblings = null;
        if (ControllerUid(pod) is { } uid
            && await Read($"/api/v1/namespaces/{escapedNs}/pods?limit=500", "the other pods") is { } pods && pods.TryGetProperty("items", out var items))
        {
            siblings = items.EnumerateArray().Select(p => new KubeObject(p.Clone(), "Pod", "v1"))
                .Where(p => p.Name != pod.Name && ControllerUid(p) == uid).ToList();
        }
        else if (ControllerUid(pod) is null)
        {
            gaps.Add("it isn't run by a controller, so there are no replicas to compare it with");
        }

        KubeObject? node = null;
        IReadOnlyList<ClusterEvent> nodeEvents = [];
        if (pod.GetString("spec", "nodeName") is { } nodeName)
        {
            if (await Read($"/api/v1/nodes/{Uri.EscapeDataString(nodeName)}", "its node") is { } n)
            {
                node = new KubeObject(n, "Node", "v1");
            }

            nodeEvents = Events(await Read($"/api/v1/events?fieldSelector={Uri.EscapeDataString($"involvedObject.kind=Node,involvedObject.name={nodeName}")}&limit=200",
                "the node's events"));
        }

        var podEvents = Events(await Read($"/api/v1/namespaces/{escapedNs}/events?fieldSelector={Uri.EscapeDataString($"involvedObject.name={pod.Name}")}&limit=200",
            "the pod's events"));

        KubeObject? metrics = null;
        if (discovery.Types.FirstOrDefault(t => t.Group == ResourceMetrics.Group && t.Plural == "pods") is { } metricsType)
        {
            try
            {
                metrics = new KubeObject(await api.GetAsync(metricsType.ObjectPath(ns, pod.Name), cancellationToken), metricsType.Kind, metricsType.GroupVersion);
            }
            catch (KubeApiException)
            {
                gaps.Add("no current usage: metrics-server didn't answer for this pod");
            }
        }
        else
        {
            gaps.Add("no current usage: this cluster doesn't run metrics-server");
        }

        var controllers = await ControllersAsync(api, discovery, pod, cancellationToken);

        OomHistory? history = null;
        if (prometheus is null)
        {
            gaps.Add("no memory history: no Prometheus was found in this cluster (one can be set in Settings → Metrics)");
        }
        else
        {
            var limit = pod.GetArray("spec", "containers").Concat(pod.GetArray("spec", "initContainers"))
                .Where(c => Str(c, "name") == container).Select(c => Memory(c, "limits")).FirstOrDefault();
            (history, var problem) = await OomHistoryReader.ReadAsync(api, prometheus, pod, container, controllers, limit, now, cancellationToken);
            if (problem is not null)
            {
                gaps.Add($"no memory history: {problem}");
            }
        }

        return Analyze(new OomInput(pod, container, now)
        {
            PodMetrics = metrics, Node = node, Siblings = siblings, PodEvents = podEvents, NodeEvents = nodeEvents, Gaps = gaps, History = history
        }) with { Controllers = controllers };
    }

    /// <summary>
    /// The oom-killed rule's finding for this container, ready for its fix (a new limit on the pod's Deployment,
    /// StatefulSet...); null when there's no such finding or nothing it could be applied to.
    /// </summary>
    public static InsightFinding? LimitFix(InsightRule oomRule, OomDiagnosis diagnosis, DateTimeOffset now) =>
        diagnosis.InitContainer
            ? null // the fix patches containers:, which would add an app container of that name
            : InsightEngine.Evaluate([oomRule], new InsightInput([diagnosis.Pod, .. diagnosis.Controllers], now) { Complete = false })
                .FirstOrDefault(f => f.Part == diagnosis.Container && ReferenceEquals(f.Object, diagnosis.Pod) && InsightFixes.CanFix(f)) is { } fix
                // sized from what it was seen to need, when its history says so (rather than half as much again)
                ? diagnosis.History?.SuggestedLimit is { } suggested
                    ? fix with { Suggestions = new Dictionary<string, string>(fix.Suggestions) { ["memory"] = suggested } }
                    : fix
                : null;

    // up the controller references: a pod's ReplicaSet, then its Deployment (as far as they can be read)
    private static async Task<IReadOnlyList<KubeObject>> ControllersAsync(IKubeApi api, DiscoveryResult discovery, KubeObject pod, CancellationToken cancellationToken)
    {
        var chain = new List<KubeObject>();
        var current = pod;
        for (var depth = 0; depth < 5; depth++)
        {
            var owner = current.GetArray("metadata", "ownerReferences")
                .FirstOrDefault(r => r.TryGetProperty("controller", out var c) && c.ValueKind == JsonValueKind.True);
            if (Str(owner, "kind") is not { } kind || Str(owner, "name") is not { } name
                || InsightScan.TypeFor(discovery, kind) is not { } type)
            {
                break;
            }

            try
            {
                current = new KubeObject(await api.GetAsync(type.ObjectPath(type.Namespaced ? current.Namespace : null, name), cancellationToken), type.Kind, type.GroupVersion);
                chain.Add(current);
            }
            catch (KubeApiException)
            {
                break; // not allowed, or gone: no fix offered from here
            }
        }

        return chain;
    }

    private static IReadOnlyList<ClusterEvent> Events(JsonElement? list) =>
        list is { } l && l.TryGetProperty("items", out var items)
            ? items.EnumerateArray().Select(e => ClusterEvents.Read(new KubeObject(e.Clone(), "Event", "v1"))).ToList()
            : [];

    private static string? ControllerUid(KubeObject pod) =>
        pod.GetArray("metadata", "ownerReferences")
            .Where(r => r.TryGetProperty("controller", out var c) && c.ValueKind == JsonValueKind.True)
            .Select(r => Str(r, "uid")).FirstOrDefault();

    // ---------- the runtime ----------

    public static OomRuntime RuntimeOf(JsonElement spec, Env env)
    {
        var image = (Str(spec, "image") ?? "").ToLowerInvariant();
        var command = string.Join(' ', Command(spec)).ToLowerInvariant();
        bool Image(params string[] hints) => hints.Any(image.Contains);
        bool Var(params string[] prefixes) => env.Names.Any(n => prefixes.Any(p => n.StartsWith(p, StringComparison.Ordinal)));

        if (Image("openjdk", "temurin", "corretto", "/jre", "jdk", "java", "zulu", "liberica", "tomcat", "jetty", "wildfly", "keycloak")
            || Var("JAVA_", "JDK_JAVA_OPTIONS", "_JAVA_OPTIONS") || command.StartsWith("java ", StringComparison.Ordinal))
        {
            return OomRuntime.Java;
        }

        if (Image("dotnet/", "/aspnet", "dotnet-") || Var("DOTNET_", "ASPNETCORE_") || command.StartsWith("dotnet ", StringComparison.Ordinal))
        {
            return OomRuntime.DotNet;
        }

        if (Image("node:", "/node:", "nodejs") || Var("NODE_OPTIONS") || command.StartsWith("node ", StringComparison.Ordinal) || command.StartsWith("npm ", StringComparison.Ordinal))
        {
            return OomRuntime.Node;
        }

        if (Var("GOMEMLIMIT", "GOGC"))
        {
            return OomRuntime.Go;
        }

        return Image("python") || Var("PYTHON") || command.StartsWith("python", StringComparison.Ordinal) ? OomRuntime.Python : OomRuntime.Unknown;
    }

    public static string RuntimeName(OomRuntime runtime) => runtime switch
    {
        OomRuntime.DotNet => ".NET",
        OomRuntime.Node => "Node.js",
        _ => runtime.ToString()
    };

    /// <summary>A container's environment as the spec gives it: literal values, and the names set from elsewhere.</summary>
    public sealed record Env(IReadOnlyDictionary<string, string> Values, IReadOnlyList<string> Unread)
    {
        public IEnumerable<string> Names => Values.Keys.Concat(Unread);

        public string? Value(string name) => Values.GetValueOrDefault(name);

        public static Env Read(JsonElement spec)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var unread = new List<string>();
            if (spec.ValueKind == JsonValueKind.Object && spec.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in env.EnumerateArray())
                {
                    if (Str(e, "name") is not { } name)
                    {
                        continue;
                    }

                    if (Str(e, "value") is { } value)
                    {
                        values[name] = value;
                    }
                    else if (e.TryGetProperty("valueFrom", out _) && IsMemorySetting(name))
                    {
                        unread.Add(name);
                    }
                }
            }

            return new Env(values, unread);
        }

        // only the ones this looks at are worth saying couldn't be read
        private static bool IsMemorySetting(string name) =>
            name is "JAVA_OPTS" or "JAVA_TOOL_OPTIONS" or "JDK_JAVA_OPTIONS" or "_JAVA_OPTIONS" or "NODE_OPTIONS" or "GOMEMLIMIT"
            || name.StartsWith("DOTNET_GC", StringComparison.Ordinal) || name == "DOTNET_gcServer";
    }

    private static IEnumerable<string> Command(JsonElement spec) =>
        new[] { "command", "args" }.SelectMany(p => spec.ValueKind == JsonValueKind.Object && spec.TryGetProperty(p, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!)
            : []);

    // ---------- sizes as each runtime writes them ----------

    [GeneratedRegex(@"-Xmx(\d+)([kKmMgGtT]?)\b")]
    private static partial Regex JavaXmx();

    [GeneratedRegex(@"-XX:MaxRAMPercentage=(\d+(?:\.\d+)?)")]
    private static partial Regex JavaRamPercent();

    [GeneratedRegex(@"--max-old-space-size=(\d+)")]
    private static partial Regex NodeOldSpace();

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)\s*(B|KiB|MiB|GiB|TiB)?$")]
    private static partial Regex GoLimit();

    /// <summary>-Xmx2g, -Xmx512m, -Xmx1048576 (bytes).</summary>
    public static decimal? JavaSize(string number, string unit) =>
        decimal.TryParse(number, CultureInfo.InvariantCulture, out var n)
            ? n * (unit.ToLowerInvariant() switch { "k" => 1024m, "m" => 1024m * 1024, "g" => 1024m * 1024 * 1024, "t" => 1024m * 1024 * 1024 * 1024, _ => 1 })
            : null;

    /// <summary>GOMEMLIMIT: bytes, or with B, KiB, MiB, GiB, TiB.</summary>
    public static decimal? GoSize(string? text) =>
        text is not null && GoLimit().Match(text.Trim()) is { Success: true } m && decimal.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, out var n)
            ? n * (m.Groups[2].Value switch { "KiB" => 1024m, "MiB" => 1024m * 1024, "GiB" => 1024m * 1024 * 1024, "TiB" => 1024m * 1024 * 1024 * 1024, _ => 1 })
            : null;

    /// <summary>.NET's GC settings are hexadecimal, with or without 0x.</summary>
    public static decimal? Hex(string? text) =>
        text is not null && long.TryParse(text.Trim().StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text.Trim()[2..] : text.Trim(),
            NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n)
            ? n
            : null;

    // ---------- helpers ----------

    private static decimal? Memory(JsonElement spec, string which) =>
        spec.ValueKind == JsonValueKind.Object && spec.TryGetProperty("resources", out var r) && r.TryGetProperty(which, out var w) && Str(w, "memory") is { } m
            ? ResourceMetrics.Parse(m)
            : null;

    private static JsonElement? LastTermination(JsonElement status) =>
        Terminated(status, "lastState") ?? Terminated(status, "state");

    private static JsonElement? Terminated(JsonElement status, string which) =>
        status.TryGetProperty(which, out var state) && state.ValueKind == JsonValueKind.Object && state.TryGetProperty("terminated", out var t) ? t : null;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? Time(JsonElement e, string name) =>
        Str(e, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    private static string Percent(decimal share) => $"{Math.Round(share * 100, MidpointRounding.AwayFromZero):0}%";

    private static string Ago(TimeSpan span) =>
        span.TotalMinutes < 1 ? "under a minute"
        : span.TotalHours < 1 ? $"{(int)span.TotalMinutes}m"
        : span.TotalDays < 1 ? $"{(int)span.TotalHours}h {span.Minutes}m"
        : $"{(int)span.TotalDays}d {span.Hours}h";
}
