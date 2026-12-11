using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using KubeKeel.Actions;
using KubeKeel.Api;
using KubeKeel.Resources;

namespace KubeKeel.Insights;

/// <summary>Everything the crash diagnosis looks at, gathered first (<see cref="CrashDiagnoser.DiagnoseAsync"/>) so judging it is a pure function.</summary>
public sealed record CrashInput(KubeObject Pod, string Container, DateTimeOffset Now)
{
    /// <summary>The last lines its previous run logged (where it ended); its current run's when there's no previous.</summary>
    public IReadOnlyList<string> Log { get; init; } = [];

    /// <summary><see cref="Log"/> is from the previous run (the one that ended), not the one running now.</summary>
    public bool LogIsPrevious { get; init; } = true;

    public IReadOnlyList<ClusterEvent> PodEvents { get; init; } = [];

    /// <summary>What runs the pod: its ReplicaSet, then that one's Deployment.</summary>
    public IReadOnlyList<KubeObject> Controllers { get; init; } = [];

    /// <summary>All of its Deployment's ReplicaSets (one a revision), to compare with the last; null when not read.</summary>
    public IReadOnlyList<KubeObject>? ReplicaSets { get; init; }

    public IReadOnlyList<string> Gaps { get; init; } = [];
}

/// <param name="Log">The log lines it was judged by (the previous run's last ones).</param>
/// <param name="Deployment">Its Deployment, when there's a revision to roll back to.</param>
public sealed record CrashDiagnosis(
    KubeObject Pod,
    string Container,
    bool InitContainer,
    IReadOnlyList<InsightEvidence> Facts,
    IReadOnlyList<DiagnosisCause> Causes,
    IReadOnlyList<ClusterEvent> Events,
    IReadOnlyList<string> Gaps,
    IReadOnlyList<string> Log,
    KubeObject? Deployment)
{
    /// <summary>The log lines a cause was found in, to point them out.</summary>
    public IReadOnlySet<string> MatchedLines { get; init; } = new HashSet<string>();
}

/// <summary>
/// "Why does this container keep crashing?" From how its last run ended (exit code, reason, the runtime's message),
/// how long it ran, what its probes did, the last lines it logged, and whether it started with the latest rollout:
/// the likely causes, each with what it's based on and what to do. A container killed for memory is left to
/// <see cref="OomDiagnoser"/>, which goes into that.
/// </summary>
public static partial class CrashDiagnoser
{
    /// <summary>How many of its last log lines are read.</summary>
    public const int LogLines = 60;

    /// <summary>At most this many causes from its logs: the most telling, then it's noise.</summary>
    private const int MaxLogCauses = 3;

    private const int MaxEvents = 15;

    public static CrashDiagnosis Analyze(CrashInput input)
    {
        var pod = input.Pod;
        var name = input.Container;
        var init = pod.GetArray("spec", "initContainers").Any(c => OomDiagnoser.Str(c, "name") == name);
        var spec = pod.GetArray("spec", init ? "initContainers" : "containers").FirstOrDefault(c => OomDiagnoser.Str(c, "name") == name);
        var status = pod.GetArray("status", init ? "initContainerStatuses" : "containerStatuses").FirstOrDefault(s => OomDiagnoser.Str(s, "name") == name);
        var ended = status.ValueKind == JsonValueKind.Object ? OomDiagnoser.LastTermination(status) : null;

        int? exitCode = ended is { } e1 && e1.TryGetProperty("exitCode", out var code) && code.TryGetInt32(out var c1) ? c1 : null;
        var reason = ended is { } e2 ? OomDiagnoser.Str(e2, "reason") : null;
        var message = ended is { } e3 ? OomDiagnoser.Str(e3, "message") : null; // the runtime's, or the app's termination message
        var ran = ended is { } e4 && OomDiagnoser.Time(e4, "startedAt") is { } started && OomDiagnoser.Time(e4, "finishedAt") is { } finished
            ? finished - started
            : (TimeSpan?)null;
        var waiting = status.ValueKind == JsonValueKind.Object && status.TryGetProperty("state", out var state) && state.TryGetProperty("waiting", out var w)
            ? OomDiagnoser.Str(w, "reason")
            : null;
        var env = OomDiagnoser.Env.Read(spec);

        var facts = new List<InsightEvidence>();
        if (exitCode is { } exit)
        {
            facts.Add(new("last exit code", $"{exit} ({ExitMeaning(exit)})"));
        }

        if (reason is not null)
        {
            facts.Add(new("how it ended", reason));
        }

        if (ran is { } r)
        {
            facts.Add(new("its last run lasted", OomHistoryReader.Ago(r)));
        }

        if (status.ValueKind == JsonValueKind.Object && status.TryGetProperty("restartCount", out var restarts))
        {
            facts.Add(new("restarts", restarts.GetRawText()));
        }

        if (waiting is not null)
        {
            facts.Add(new("now", waiting));
        }

        if (OomDiagnoser.Str(spec, "image") is { } image)
        {
            facts.Add(new("image", image));
        }

        var gaps = input.Gaps.ToList();
        if (input.Log.Count == 0)
        {
            gaps.Add("it logged nothing that could be read (or its logs are gone)");
        }
        else if (!input.LogIsPrevious)
        {
            gaps.Add("its previous run's logs weren't there: these are from the run now, which may not have got as far");
        }

        var causes = new List<DiagnosisCause>();
        var matched = new HashSet<string>();

        if (reason == "OOMKilled")
        {
            causes.Add(new DiagnosisCause("oom", "It's killed for running out of memory", DiagnosisLikelihood.Likely,
                [$"its last run ended OOMKilled (exit code {exitCode ?? 137})"],
                "The memory diagnosis goes into why: the container's limit or the node's, its runtime's heap settings, and (with " +
                "Prometheus) whether it leaks or needs more.")
            { Actions = DiagnosisAction.OomDiagnosis });
        }
        else
        {
            var probeKilled = Probes(input, spec, ran, causes);
            HowItEnded(spec, init, exitCode, reason, message, probeKilled, causes);
            FromLogs(input, env, spec, message, causes, matched);
            if (!probeKilled && exitCode is not null and not 0 && !causes.Any(c => c.Likelihood == DiagnosisLikelihood.Likely))
            {
                causes.Add(new DiagnosisCause("exits-with-error", $"It exits with an error (exit code {exitCode})", DiagnosisLikelihood.Possible,
                    [LastErrorLine(input.Log) is { } line ? $"the last thing it logged: “{Trim(line)}”" : "its logs don't say why"],
                    "Its previous run's logs end where it stopped: read back from there for the first error.")
                { Actions = DiagnosisAction.Logs });
            }
        }

        Rollout(input, causes);

        var events = input.PodEvents
            .Where(ev => ev.IsWarning || ev.Reason is "Killing" or "BackOff" or "Started")
            .OrderByDescending(ev => ev.LastSeen)
            .Take(MaxEvents)
            .ToList();

        var deployment = input.Controllers.FirstOrDefault(o => o.Kind == "Deployment");
        return new CrashDiagnosis(pod, name, init, facts, causes.OrderBy(cause => cause.Likelihood).ToList(), events, gaps, input.Log,
            causes.Any(cause => cause.Actions.HasFlag(DiagnosisAction.Rollback)) ? deployment : null)
        { MatchedLines = matched };
    }

    // ---------- its probes ----------

    // Whether a liveness (or startup) probe is what restarts it: the kubelet's own events say so ("Container x failed
    // liveness probe, will be restarted"), with why the check failed. Against how long it ran and what the probe
    // allows, that tells "killed before it had started" from "fails while it runs".
    private static bool Probes(CrashInput input, JsonElement spec, TimeSpan? ran, List<DiagnosisCause> causes)
    {
        var name = input.Container;
        foreach (var kind in new[] { "startup", "liveness" })
        {
            var kills = input.PodEvents.Where(e => e.Reason == "Killing" && e.Message is { } m
                && m.Contains($"Container {name} failed {kind} probe", StringComparison.Ordinal)).ToList();
            var failures = input.PodEvents.Where(e => e.Reason == "Unhealthy" && e.Message is { } m
                && m.StartsWith($"{char.ToUpperInvariant(kind[0])}{kind[1..]} probe failed", StringComparison.Ordinal)).ToList();
            if (kills.Count == 0)
            {
                continue;
            }

            var probe = spec.ValueKind == JsonValueKind.Object && spec.TryGetProperty($"{kind}Probe", out var p) ? p : default;
            var allows = Allowance(probe);
            var detail = failures.OrderByDescending(f => f.LastSeen).Select(f => f.Message!).FirstOrDefault() is { } latest
                ? latest[(latest.IndexOf(':') + 1)..].Trim()
                : null;

            var evidence = new List<string>
            {
                $"the kubelet restarted it {kills.Sum(k => k.Count)} time{(kills.Sum(k => k.Count) == 1 ? "" : "s")} for failing its {kind} probe"
            };
            if (detail is not null)
            {
                evidence.Add($"the check failed with: “{Trim(detail)}”");
            }

            if (probe.ValueKind == JsonValueKind.Object)
            {
                evidence.Add($"the probe: {DescribeProbe(probe)}, so it has about {OomHistoryReader.Ago(allows)} before it's restarted");
            }

            // killed about as soon as the probe allows, and nothing was listening yet: it hadn't finished starting
            // a run lasts what the probe allows plus however long it then takes to stop: up to the grace period, all of
            // it when the process ignores SIGTERM (as a program running as PID 1 without a handler does)
            var grace = TimeSpan.FromSeconds(input.Pod.GetInt64("spec", "terminationGracePeriodSeconds") ?? 30);
            var tooSoon = kind == "liveness" && ran is { } r && r <= allows + grace + PeriodOf(probe) * 2
                && (detail is null || NotListening().IsMatch(detail));
            if (tooSoon)
            {
                evidence.Add($"its last run lasted {OomHistoryReader.Ago(ran!.Value)}: about what the probe allows, plus the {OomHistoryReader.Ago(grace)} " +
                             "it's given to stop, so it may not have finished starting");
                causes.Add(new DiagnosisCause("liveness-before-started", "The liveness probe kills it before it has started", DiagnosisLikelihood.Likely, evidence,
                    "It's restarted for not answering while it's still starting up. Add a startupProbe (the liveness probe waits until it " +
                    "passes), or give the liveness probe a longer initialDelaySeconds; and look at what makes starting slow.")
                { Actions = DiagnosisAction.Logs });
            }
            else
            {
                causes.Add(new DiagnosisCause($"{kind}-probe", $"Its {kind} probe fails, so it's restarted", DiagnosisLikelihood.Likely, evidence,
                    kind == "startup"
                        ? "It doesn't pass its startup probe in time: allow longer (failureThreshold × periodSeconds), or find out why starting " +
                          "takes so long (its logs, something it waits for)."
                        : "Check that the probe's path and port are what it serves, and that the check only asks \"am I stuck?\": one that " +
                          "depends on a database or another service restarts it whenever those are slow. A slow check needs a longer " +
                          "timeoutSeconds.")
                { Actions = DiagnosisAction.Logs });
            }

            return true;
        }

        return false;
    }

    // what a probe allows before it gives up: its initial delay, then failureThreshold failed checks, periodSeconds apart
    private static TimeSpan Allowance(JsonElement probe) =>
        TimeSpan.FromSeconds(Seconds(probe, "initialDelaySeconds", 0) + Seconds(probe, "periodSeconds", 10) * Seconds(probe, "failureThreshold", 3));

    private static TimeSpan PeriodOf(JsonElement probe) => TimeSpan.FromSeconds(Seconds(probe, "periodSeconds", 10));

    private static int Seconds(JsonElement probe, string name, int fallback) =>
        probe.ValueKind == JsonValueKind.Object && probe.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : fallback;

    private static string DescribeProbe(JsonElement probe)
    {
        string What()
        {
            if (probe.TryGetProperty("httpGet", out var http))
            {
                return $"GET {OomDiagnoser.Str(http, "path") ?? "/"} on port {(http.TryGetProperty("port", out var port) ? port.ToString() : "?")}";
            }

            if (probe.TryGetProperty("tcpSocket", out var tcp))
            {
                return $"a connection to port {(tcp.TryGetProperty("port", out var port) ? port.ToString() : "?")}";
            }

            if (probe.TryGetProperty("grpc", out var grpc))
            {
                return $"gRPC health on port {(grpc.TryGetProperty("port", out var port) ? port.ToString() : "?")}";
            }

            return probe.TryGetProperty("exec", out var exec) && exec.TryGetProperty("command", out var command)
                ? $"running {string.Join(' ', command.EnumerateArray().Select(a => a.GetString()))}"
                : "a check";
        }

        return $"{What()}, after {Seconds(probe, "initialDelaySeconds", 0)}s, every {Seconds(probe, "periodSeconds", 10)}s, " +
               $"{Seconds(probe, "failureThreshold", 3)} failures in a row (each allowed {Seconds(probe, "timeoutSeconds", 1)}s)";
    }

    [GeneratedRegex(@"connection refused|connect: |no such host|EOF|i/o timeout|context deadline exceeded|Client\.Timeout", RegexOptions.IgnoreCase)]
    private static partial Regex NotListening();

    // ---------- how it ended ----------

    private static void HowItEnded(JsonElement spec, bool init, int? exitCode, string? reason, string? message, bool probeKilled, List<DiagnosisCause> causes)
    {
        var said = message ?? "";
        var command = string.Join(' ', new[] { "command", "args" }
            .SelectMany(p => spec.ValueKind == JsonValueKind.Object && spec.TryGetProperty(p, out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(a => a.GetString() ?? "")
                : []));
        var runs = command.Length > 0 ? $"its command: {Trim(command)}" : "the image's own entrypoint (the spec sets no command)";

        if (said.Contains("exec format error", StringComparison.OrdinalIgnoreCase))
        {
            causes.Add(new DiagnosisCause("wrong-architecture", "Its image is built for another CPU architecture", DiagnosisLikelihood.Likely,
                [$"the runtime said: “{Trim(said)}”"],
                "The image's binaries are for a different CPU than the node's (amd64 and arm64, say). Build it for the node's " +
                "architecture, or as a multi-architecture image, or run it on nodes of the architecture it's built for (a nodeSelector on " +
                "kubernetes.io/arch)."));
            return;
        }

        if (exitCode == 127 || (reason is "StartError" or "ContainerCannotRun" && (said.Contains("executable file not found", StringComparison.OrdinalIgnoreCase)
                                                                                     || said.Contains("no such file or directory", StringComparison.OrdinalIgnoreCase))))
        {
            causes.Add(new DiagnosisCause("command-not-found", "Its command isn't in the image", DiagnosisLikelihood.Likely,
                [said.Length > 0 ? $"the runtime said: “{Trim(said)}”" : "exit code 127: command not found", runs],
                "Check the command's spelling and path, and that the image has it (a slim or distroless image may have no shell or " +
                "tools; a command that starts with sh -c needs a shell in the image)."));
            return;
        }

        if (exitCode == 126 || (reason is "StartError" or "ContainerCannotRun" && said.Contains("permission denied", StringComparison.OrdinalIgnoreCase)))
        {
            causes.Add(new DiagnosisCause("command-not-runnable", "Its command can't be run", DiagnosisLikelihood.Likely,
                [said.Length > 0 ? $"the runtime said: “{Trim(said)}”" : "exit code 126: found, but not executable", runs],
                "The file isn't executable (chmod +x when building the image), or it's a script whose interpreter (the #! line) " +
                "isn't in the image, or it's on a volume mounted noexec."));
            return;
        }

        switch (exitCode)
        {
            case 0 when !init:
                causes.Add(new DiagnosisCause("exits-cleanly", "It finishes: its command runs, then ends", DiagnosisLikelihood.Likely,
                    ["exit code 0: it ended without an error", runs],
                    "A Deployment restarts a container whenever its process ends, even successfully. Either it's a task that's meant " +
                    "to finish (run it as a Job or CronJob), or its main process doesn't stay in the foreground: a server started in " +
                    "the background (with & or a daemon flag), or a shell script that returns once it has started something."));
                break;

            case 139:
                causes.Add(new DiagnosisCause("segfault", "It crashes in native code (a segmentation fault)", DiagnosisLikelihood.Possible,
                    ["exit code 139: SIGSEGV"],
                    "A crash in native code: a library built for another platform (musl and glibc images mixed), a native dependency's " +
                    "bug, or a stack that's too small. Its logs may show the last thing it did."));
                break;

            case 134:
                causes.Add(new DiagnosisCause("abort", "It aborts itself", DiagnosisLikelihood.Possible,
                    ["exit code 134: SIGABRT"],
                    "Something in it gave up on purpose: a failed assertion, a runtime's fatal error (.NET's fail-fast, a C++ " +
                    "exception nothing caught), or the C library finding memory corrupted. Its last log lines usually say which."));
                break;

            case 137 when !probeKilled:
                causes.Add(new DiagnosisCause("sigkill", "It's killed from outside (SIGKILL)", DiagnosisLikelihood.Possible,
                    [$"exit code 137 ({reason ?? "no reason given"}): killed, not crashed, and not for memory"],
                    "Something stopped it hard: a liveness probe (its events would say), not stopping within terminationGracePeriodSeconds " +
                    "after being asked to, or a process on the node (the node's own memory killer, a security agent)."));
                break;

            case 143 when !probeKilled:
                causes.Add(new DiagnosisCause("sigterm", "It's asked to stop (SIGTERM), and does", DiagnosisLikelihood.Possible,
                    ["exit code 143: it stopped when told to"],
                    "Kubernetes stops containers this way when a probe fails or the pod is being replaced. If nothing in its events says " +
                    "why, something inside the container may be sending it (a supervisor, a script's own trap)."));
                break;
        }
    }

    // ---------- what it logged ----------

    private sealed record LogPattern(string Id, Regex Match, Func<Match, string, string> Title, string Fix, DiagnosisLikelihood Likelihood = DiagnosisLikelihood.Likely);

    private static readonly LogPattern[] Patterns =
    [
        new("cant-resolve", Dns(), (m, line) => HostIn(line) is { } host ? $"It can't resolve {host}" : "A name it looks up doesn't resolve",
            "Check the name. A Service is <service>.<namespace> (or …svc.cluster.local); its short name only resolves within its own " +
            "namespace. Check that the Service exists, and outside the cluster, that DNS can see the name."),
        new("cant-connect", Refused(), (m, line) => Endpoint(line) is { } target ? $"It can't connect to {target}" : "It can't connect to something it needs",
            "Is that up, and does its Service select ready pods (an empty Endpoints list refuses everything)? If it starts before what " +
            "it depends on, have it retry with a back-off rather than exit, or wait in an init container. A NetworkPolicy can also block it."),
        new("missing-config", MissingConfig(), (m, line) => ConfigName(m) is { } setting ? $"Configuration it needs is missing ({setting})" : "Configuration it needs is missing",
            "Set it in the Deployment (env, or envFrom a ConfigMap or Secret). If it is set, check its value, and that the ConfigMap or " +
            "Secret it comes from has that key."),
        new("read-only", ReadOnly(), (_, _) => "It writes where the filesystem is read-only",
            "Mount an emptyDir where it writes (/tmp, a cache or data directory), keeping the root filesystem read-only."),
        new("permission", Permission(), (_, _) => "It isn't allowed to do something it needs",
            "Often a file or directory owned by root while it runs as another user: set fsGroup for volumes, chown in the image, or " +
            "give it the path it should write to. Binding a port below 1024 as non-root is refused too: use a higher one."),
        new("missing-file", MissingFile(), (_, line) => PathIn(line) is { } path ? $"A file it needs isn't there ({path})" : "A file it needs isn't there",
            "Is it meant to come from a volume (a ConfigMap, Secret or PersistentVolume)? Check the volumeMount's mountPath and subPath, " +
            "and that the key exists. A file baked into the image may be missing from this build."),
        new("port-in-use", PortInUse(), (_, _) => "Its port is already taken",
            "Something else in the pod listens on that port: containers in a pod share ports (a sidecar), or the image starts two " +
            "servers. With hostNetwork, it's the node's port."),
        new("heap", Heap(), (_, _) => "It runs out of its own heap",
            "The runtime's heap limit, not the container's, was reached (it wasn't killed by the kernel). Raise the runtime's limit " +
            "(-Xmx or -XX:MaxRAMPercentage, --max-old-space-size, DOTNET_GCHeapHardLimitPercent) if the container's limit has room, " +
            "or both; or find what holds so much."),
        new("credentials", Credentials(), (_, _) => "Something it signs in to refuses it",
            "Check the credentials it's given (usually a Secret): rotated passwords, a user that doesn't exist on that server, a token " +
            "that expired. Its value is what's used, not what the Secret says now, until it's restarted."),
        new("certificate", Certificate(), (_, _) => "A certificate isn't trusted", "It doesn't trust a certificate it's shown: a private " +
            "CA that isn't in the image's trust store (mount it, and point the runtime at it), an expired certificate, or a name that " +
            "doesn't match.", DiagnosisLikelihood.Possible),
    ];

    private static void FromLogs(CrashInput input, OomDiagnoser.Env env, JsonElement spec, string? message, List<DiagnosisCause> causes, HashSet<string> matched)
    {
        // the termination message (written by the app, or the end of its log) and the log: latest first, the line
        // just before it stopped is usually the one that says why
        var lines = (message ?? "").Split('\n').Concat(input.Log).Where(l => l.Trim().Length > 0).Reverse().ToList();
        var found = 0;
        foreach (var pattern in Patterns)
        {
            if (found == MaxLogCauses)
            {
                break;
            }

            foreach (var line in lines)
            {
                if (pattern.Match.Match(line) is not { Success: true } m)
                {
                    continue;
                }

                var evidence = new List<string> { $"{(input.LogIsPrevious ? "its last run" : "it")} logged: “{Trim(line)}”" };
                if (pattern.Id == "missing-config" && ConfigName(m) is { } setting && !env.Names.Contains(setting))
                {
                    evidence.Add($"{setting} isn't set in the container's environment{(HasEnvFrom(spec) ? " (unless it comes from an envFrom ConfigMap or Secret)" : "")}");
                }

                if (pattern.Id is "read-only" or "permission" && SecurityContext(input.Pod, spec) is { Length: > 0 } context)
                {
                    evidence.Add($"it runs with {context}");
                }

                causes.Add(new DiagnosisCause(pattern.Id, pattern.Title(m, line), pattern.Likelihood, evidence, pattern.Fix) { Actions = DiagnosisAction.Logs });
                matched.Add(line);
                found++;
                break;
            }
        }
    }

    private static bool HasEnvFrom(JsonElement spec) =>
        spec.ValueKind == JsonValueKind.Object && spec.TryGetProperty("envFrom", out var from) && from.ValueKind == JsonValueKind.Array && from.GetArrayLength() > 0;

    private static string SecurityContext(KubeObject pod, JsonElement spec)
    {
        var parts = new List<string>();
        var container = spec.ValueKind == JsonValueKind.Object && spec.TryGetProperty("securityContext", out var sc) ? sc : default;
        var podContext = pod.Get("spec", "securityContext");
        string? Of(string field) =>
            container.ValueKind == JsonValueKind.Object && container.TryGetProperty(field, out var v) ? v.ToString()
            : podContext is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(field, out var pv) ? pv.ToString() : null;

        if (Of("readOnlyRootFilesystem") is "True" or "true")
        {
            parts.Add("a read-only root filesystem");
        }

        if (Of("runAsUser") is { } user)
        {
            parts.Add($"user {user}");
        }
        else if (Of("runAsNonRoot") is "True" or "true")
        {
            parts.Add("runAsNonRoot");
        }

        return string.Join(", ", parts);
    }

    private static string? LastErrorLine(IReadOnlyList<string> log) =>
        log.Reverse().FirstOrDefault(l => AnError().IsMatch(l)) ?? log.LastOrDefault(l => l.Trim().Length > 0);

    [GeneratedRegex(@"no such host|Name or service not known|Temporary failure in name resolution|getaddrinfo (ENOTFOUND|EAI_AGAIN)|could not translate host name|UnknownHostException|nodename nor servname", RegexOptions.IgnoreCase)]
    private static partial Regex Dns();

    [GeneratedRegex(@"connection refused|ECONNREFUSED|No route to host|EHOSTUNREACH|i/o timeout|Connection timed out|ETIMEDOUT|connect timed out|Connection reset by peer", RegexOptions.IgnoreCase)]
    private static partial Regex Refused();

    // setting names are upper case (DATABASE_URL): case matters here, or any "the value is required" would name one
    [GeneratedRegex(@"(?:[Ee]nvironment variable|[Ee]nv var)\s+[""']?(?<name>[A-Z_][A-Z0-9_]*)[""']?\s+(?:is\s+)?(?:not set|missing|required|undefined)|KeyError: '(?<name>[A-Z_][A-Z0-9_]*)'|[""']?(?<name>[A-Z][A-Z0-9_]{2,})[""']?\s+(?:is required|must be set|is not set|not set|is missing)|[Mm]issing required (?:configuration|setting|environment variable|config)")]
    private static partial Regex MissingConfig();

    [GeneratedRegex(@"Read-only file system|EROFS")]
    private static partial Regex ReadOnly();

    [GeneratedRegex(@"Permission denied|EACCES|Operation not permitted|EPERM|AccessDeniedException")]
    private static partial Regex Permission();

    [GeneratedRegex(@"No such file or directory|ENOENT|FileNotFoundException|DirectoryNotFoundException|cannot open|can't open file")]
    private static partial Regex MissingFile();

    [GeneratedRegex(@"address already in use|EADDRINUSE|port is already allocated|Failed to bind|bind: address", RegexOptions.IgnoreCase)]
    private static partial Regex PortInUse();

    [GeneratedRegex(@"java\.lang\.OutOfMemoryError|OutOfMemoryException|JavaScript heap out of memory|\bMemoryError\b|runtime: out of memory|fatal error: out of memory")]
    private static partial Regex Heap();

    [GeneratedRegex(@"password authentication failed|Access denied for user|authentication failed|Login failed for user|invalid credentials|401 Unauthorized|AuthenticationException|NOAUTH|WRONGPASS", RegexOptions.IgnoreCase)]
    private static partial Regex Credentials();

    [GeneratedRegex(@"x509:|certificate verify failed|PKIX path|SSLHandshakeException|unable to get local issuer certificate|certificate signed by unknown authority|certificate has expired")]
    private static partial Regex Certificate();

    [GeneratedRegex(@"Exception|Traceback \(most recent call last\)|panic:|\bFATAL\b|[Ff]atal error|\bERROR\b|Unhandled exception|\berror:", RegexOptions.None)]
    private static partial Regex AnError();

    // host:port in a line (the last: "dial tcp 10.0.0.1:5432" or "db.shop:5432"); a host from a DNS failure; a path
    [GeneratedRegex(@"(?<host>[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?):(?<port>\d{2,5})\b")]
    private static partial Regex HostPort();

    [GeneratedRegex(@"(?:lookup |ENOTFOUND |host name [""']|UnknownHostException: |resolve host:? |resolve [""'])(?<host>[A-Za-z0-9][A-Za-z0-9.-]*[A-Za-z0-9])")]
    private static partial Regex LookedUp();

    [GeneratedRegex(@"(?<path>(?:/[\w.@+-]+){2,})")]
    private static partial Regex FilePath();

    private static string? Endpoint(string line) => HostPort().Matches(line).LastOrDefault() is { } m ? $"{m.Groups["host"].Value}:{m.Groups["port"].Value}" : null;

    private static string? HostIn(string line) => LookedUp().Match(line) is { Success: true } m ? m.Groups["host"].Value : null;

    private static string? PathIn(string line) => FilePath().Match(line) is { Success: true } m ? m.Groups["path"].Value : null;

    private static string? ConfigName(Match m) =>
        m.Groups["name"] is { Success: true } g && g.Value.Length > 0 ? g.Value : null;

    // ---------- the latest rollout ----------

    // Started with the newest revision, while the previous one runs (or ran) fine: the change is the likely cause, and
    // what changed (image, environment, command) is the evidence. A rollback restores service while it's looked at.
    private static void Rollout(CrashInput input, List<DiagnosisCause> causes)
    {
        if (input.ReplicaSets is not { } sets || input.Controllers.FirstOrDefault() is not { Kind: "ReplicaSet" } own
            || input.Controllers.FirstOrDefault(o => o.Kind == "Deployment") is not { } deployment)
        {
            return;
        }

        var revision = RollbackAction.Revision(own);
        var previous = sets.Where(s => RollbackAction.Revision(s) is var r && r > 0 && r < revision)
            .OrderByDescending(RollbackAction.Revision).FirstOrDefault();
        if (previous is null || own.GetTime("metadata", "creationTimestamp") is not { } created)
        {
            return;
        }

        var age = input.Now - created;
        var previousReady = previous.GetInt64("status", "readyReplicas") ?? 0;
        if (previousReady == 0 && age > TimeSpan.FromDays(1))
        {
            return; // a day old, and nothing to compare it with that still runs: no reason to blame the change
        }

        var changes = Changes(previous, own, input.Container);
        if (previousReady == 0 && changes.Count == 0)
        {
            return;
        }

        var evidence = new List<string> { $"it runs revision {revision}, rolled out {OomHistoryReader.Ago(age)} ago" };
        evidence.AddRange(changes);
        if (previousReady > 0)
        {
            evidence.Add($"revision {RollbackAction.Revision(previous)} still has {previousReady} ready pod{(previousReady == 1 ? "" : "s")}: that version runs");
        }

        causes.Add(new DiagnosisCause("rollout", $"It broke with the latest rollout (revision {revision})",
            previousReady > 0 ? DiagnosisLikelihood.Likely : DiagnosisLikelihood.Possible, evidence,
            $"Roll {deployment.Name} back to revision {RollbackAction.Revision(previous)} to restore service, then look at what changed " +
            "(above) before rolling forward again.")
        { Actions = DiagnosisAction.Rollback });
    }

    /// <summary>What changed in a container between two revisions' pod templates: image, environment, command.</summary>
    public static IReadOnlyList<string> Changes(KubeObject before, KubeObject after, string container)
    {
        JsonElement Of(KubeObject rs) => rs.GetArray("spec", "template", "spec", "containers").FirstOrDefault(c => OomDiagnoser.Str(c, "name") == container);
        var (a, b) = (Of(before), Of(after));
        var changes = new List<string>();
        if (a.ValueKind != JsonValueKind.Object || b.ValueKind != JsonValueKind.Object)
        {
            return changes;
        }

        if (OomDiagnoser.Str(a, "image") is var oldImage && OomDiagnoser.Str(b, "image") is var newImage && oldImage != newImage)
        {
            changes.Add($"the image changed: {oldImage} → {newImage}");
        }

        var (oldEnv, newEnv) = (EnvOf(a), EnvOf(b));
        var added = newEnv.Keys.Except(oldEnv.Keys).Order().ToList();
        var removed = oldEnv.Keys.Except(newEnv.Keys).Order().ToList();
        var altered = newEnv.Keys.Intersect(oldEnv.Keys).Where(k => newEnv[k] != oldEnv[k]).Order().ToList();
        if (added.Count + removed.Count + altered.Count > 0)
        {
            changes.Add("its environment changed: " + string.Join("; ", new[]
            {
                added.Count > 0 ? $"added {string.Join(", ", added)}" : null,
                removed.Count > 0 ? $"removed {string.Join(", ", removed)}" : null,
                altered.Count > 0 ? $"changed {string.Join(", ", altered)}" : null
            }.OfType<string>()));
        }

        if (Raw(a, "command") != Raw(b, "command") || Raw(a, "args") != Raw(b, "args"))
        {
            changes.Add("its command or arguments changed");
        }

        return changes;
    }

    // env by name: a literal value, or where it comes from (a change of ConfigMap or key is a change)
    private static Dictionary<string, string> EnvOf(JsonElement container) =>
        container.TryGetProperty("env", out var env) && env.ValueKind == JsonValueKind.Array
            ? env.EnumerateArray().Where(e => OomDiagnoser.Str(e, "name") is not null)
                .GroupBy(e => OomDiagnoser.Str(e, "name")!).ToDictionary(g => g.Key, g => g.Last().TryGetProperty("value", out var v) ? v.ToString() : g.Last().GetRawText())
            : [];

    private static string Raw(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.GetRawText() : "";

    // ---------- reading it from the cluster ----------

    /// <summary>Gathers what <see cref="Analyze"/> looks at (each read on its own: one that fails becomes a gap) and judges it.</summary>
    public static async Task<CrashDiagnosis> DiagnoseAsync(IKubeApi api, DiscoveryResult discovery, KubeObject pod, string container, DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var gaps = new List<string>();
        var ns = pod.Namespace ?? "default";
        var escapedNs = Uri.EscapeDataString(ns);

        try
        {
            pod = new KubeObject(await api.GetAsync($"/api/v1/namespaces/{escapedNs}/pods/{Uri.EscapeDataString(pod.Name)}", cancellationToken), "Pod", "v1");
        }
        catch (KubeApiException e)
        {
            gaps.Add(e.IsDenied ? "no permission to read the pod again (this is how it was)" : $"couldn't read the pod again: {e.Message}");
        }

        // the run that ended; when there's none (or it's gone), the one now
        var log = await LogAsync(api, pod, container, previous: true, cancellationToken);
        var logIsPrevious = log.Count > 0;
        if (!logIsPrevious)
        {
            log = await LogAsync(api, pod, container, previous: false, cancellationToken);
        }

        IReadOnlyList<ClusterEvent> events = [];
        try
        {
            events = OomDiagnoser.Events(await api.GetAsync(
                $"/api/v1/namespaces/{escapedNs}/events?fieldSelector={Uri.EscapeDataString($"involvedObject.name={pod.Name}")}&limit=200", cancellationToken));
        }
        catch (KubeApiException e)
        {
            gaps.Add(e.IsDenied ? "no permission to read the pod's events (so its probes can't be judged)" : $"couldn't read the pod's events: {e.Message}");
        }

        var controllers = await OomDiagnoser.ControllersAsync(api, discovery, pod, cancellationToken);

        IReadOnlyList<KubeObject>? replicaSets = null;
        if (controllers.FirstOrDefault(c => c.Kind == "Deployment") is { } deployment)
        {
            try
            {
                var list = await api.GetAsync($"/apis/apps/v1/namespaces/{escapedNs}/replicasets?limit=500", cancellationToken);
                replicaSets = list.TryGetProperty("items", out var items)
                    ? items.EnumerateArray().Select(i => new KubeObject(i.Clone(), "ReplicaSet", "apps/v1"))
                        .Where(rs => rs.GetArray("metadata", "ownerReferences").Any(o => OomDiagnoser.Str(o, "uid") == deployment.Uid)).ToList()
                    : [];
            }
            catch (KubeApiException e)
            {
                gaps.Add(e.IsDenied ? "no permission to list ReplicaSets (so it isn't compared with the previous revision)" : $"couldn't list ReplicaSets: {e.Message}");
            }
        }

        return Analyze(new CrashInput(pod, container, now)
        {
            Log = log, LogIsPrevious = logIsPrevious, PodEvents = events, Controllers = controllers, ReplicaSets = replicaSets, Gaps = gaps
        });
    }

    private static async Task<IReadOnlyList<string>> LogAsync(IKubeApi api, KubeObject pod, string container, bool previous, CancellationToken cancellationToken)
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
            // no previous run, or its logs are gone (or not allowed): what there is, is judged
        }

        return lines;
    }

    // ---------- helpers ----------

    /// <summary>What an exit code means, as far as it can say on its own.</summary>
    public static string ExitMeaning(int code) => code switch
    {
        0 => "finished without an error",
        1 => "an error",
        2 => "misused: bad arguments, or a shell error",
        126 => "found, but couldn't be run",
        127 => "command not found",
        > 128 and < 160 => $"killed by {Signal(code - 128)}",
        _ => "an error"
    };

    private static string Signal(int signal) => signal switch
    {
        2 => "SIGINT",
        6 => "SIGABRT",
        9 => "SIGKILL",
        11 => "SIGSEGV",
        15 => "SIGTERM",
        _ => $"signal {signal.ToString(CultureInfo.InvariantCulture)}"
    };

    private static string Trim(string text)
    {
        var one = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return one.Length > 220 ? one[..217] + "…" : one;
    }
}
