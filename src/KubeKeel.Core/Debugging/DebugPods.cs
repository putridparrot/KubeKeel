using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using KubeKeel.Api;

namespace KubeKeel.Debugging;

/// <summary>
/// Debug shells, like <c>kubectl debug</c>:
/// <list type="bullet">
///   <item>an <b>ephemeral container</b> added to a running pod, sharing a container's process namespace (so its
///   processes and files under /proc/1/root are visible); it can't be removed and goes when the pod does;</item>
///   <item>a <b>node debug pod</b>: privileged, on the node's network, PID and IPC namespaces, with the node's root
///   filesystem at /host; the shell chroots into it. Deleted when the shell closes, and it stops by itself after
///   <see cref="NodePodLifetime"/> in case the app goes away first.</item>
/// </list>
/// Both run a keep-alive command and the shell is an exec into them, so a shell can be reopened.
/// </summary>
public static class DebugPods
{
    /// <summary>A node debug pod ends itself after this long, if it's never deleted (the app crashed or was killed).</summary>
    public static readonly TimeSpan NodePodLifetime = TimeSpan.FromHours(4);

    /// <summary>How long to wait for the image to be pulled and the container to start.</summary>
    public static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(3);

    public const string ManagedByLabel = "app.kubernetes.io/managed-by";
    public const string DebugLabel = "kubekeel.io/debug";

    // sleeps until stopped; runs in busybox, alpine and most images (sh, sleep, wait)
    private const string KeepAlive = "trap 'exit 0' TERM INT; while true; do sleep 3600 & wait $!; done";

    /// <summary>The node's own shell (bash if it has one) via chroot; the debug container's when the node has none.</summary>
    public static readonly IReadOnlyList<string> NodeShellCommand =
    [
        "sh", "-c",
        "if [ -x /host/bin/sh ] || [ -x /host/usr/bin/sh ]; then " +
        "exec chroot /host sh -c 'if command -v bash >/dev/null 2>&1; then exec bash; else exec sh; fi'; " +
        "else echo \"This node has no shell of its own; you're in the debug container, with the node's files at /host.\"; exec sh; fi"
    ];

    // ---------- manifests ----------

    /// <summary>The patch (strategic merge, to the pod's ephemeralcontainers subresource) that adds a debug container.</summary>
    public static string EphemeralContainerPatch(string name, string image, string? targetContainer)
    {
        var container = new JsonObject
        {
            ["name"] = name,
            ["image"] = image,
            ["imagePullPolicy"] = "IfNotPresent",
            ["command"] = new JsonArray("sh", "-c", KeepAlive),
            ["terminationMessagePolicy"] = "File"
        };
        if (!string.IsNullOrEmpty(targetContainer))
        {
            container["targetContainerName"] = targetContainer; // its processes are visible to the debugger
        }

        return new JsonObject { ["spec"] = new JsonObject { ["ephemeralContainers"] = new JsonArray(container) } }.ToJsonString();
    }

    public static string NodeDebugPod(string name, string ns, string node, string image) => new JsonObject
    {
        ["apiVersion"] = "v1",
        ["kind"] = "Pod",
        ["metadata"] = new JsonObject
        {
            ["name"] = name,
            ["namespace"] = ns,
            ["labels"] = new JsonObject { [ManagedByLabel] = "kubekeel", [DebugLabel] = "node" }
        },
        ["spec"] = new JsonObject
        {
            ["nodeName"] = node,
            ["hostPID"] = true,
            ["hostNetwork"] = true,
            ["hostIPC"] = true,
            ["restartPolicy"] = "Never",
            ["terminationGracePeriodSeconds"] = 0,
            ["activeDeadlineSeconds"] = (long)NodePodLifetime.TotalSeconds,
            ["tolerations"] = new JsonArray(new JsonObject { ["operator"] = "Exists" }), // tainted nodes too
            ["containers"] = new JsonArray(new JsonObject
            {
                ["name"] = "debugger",
                ["image"] = image,
                ["imagePullPolicy"] = "IfNotPresent",
                ["command"] = new JsonArray("sh", "-c", KeepAlive),
                ["securityContext"] = new JsonObject { ["privileged"] = true },
                ["volumeMounts"] = new JsonArray(new JsonObject { ["name"] = "host-root", ["mountPath"] = "/host" })
            }),
            ["volumes"] = new JsonArray(new JsonObject
            {
                ["name"] = "host-root",
                ["hostPath"] = new JsonObject { ["path"] = "/" }
            })
        }
    }.ToJsonString();

    /// <summary>"debugger-x7k2q", as kubectl names them.</summary>
    public static string NewName(string prefix)
    {
        const string alphabet = "bcdfghjklmnpqrstvwxz2456789"; // kubectl's: no vowels, so no words
        var suffix = string.Concat(Enumerable.Range(0, 5).Select(_ => alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]));
        var safe = new string(prefix.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '-').ToArray()).Trim('-');
        var name = $"{safe}-{suffix}";
        return name.Length <= 63 ? name : $"{safe[..(62 - suffix.Length)].TrimEnd('-')}-{suffix}";
    }

    // ---------- start, wait, clean up ----------

    /// <summary>Adds a debug container to <paramref name="pod"/> and waits for it to run; returns its name.</summary>
    public static async Task<string> StartEphemeralAsync(IKubeApi api, string ns, string pod, string image, string? targetContainer,
        IProgress<string>? progress = null, Func<TimeSpan, CancellationToken, Task>? delay = null, CancellationToken cancellationToken = default)
    {
        var name = NewName("debugger");
        progress?.Report($"Adding debug container {name} ({image})…");
        await api.PatchAsync($"{PodPath(ns, pod)}/ephemeralcontainers", "application/strategic-merge-patch+json",
            EphemeralContainerPatch(name, image, targetContainer), cancellationToken);

        await WaitForEphemeralAsync(api, ns, pod, name, progress, delay, cancellationToken);
        return name;
    }

    /// <summary>Waits for an ephemeral container (just added, or found in the pod) to be running.</summary>
    public static Task WaitForEphemeralAsync(IKubeApi api, string ns, string pod, string name, IProgress<string>? progress = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, CancellationToken cancellationToken = default) =>
        WaitAsync(api, ns, pod, json => EphemeralState(json, name), progress, delay, cancellationToken);

    /// <summary>Creates a node debug pod and waits for it to run; returns its name (delete it with <see cref="DeletePodAsync"/>).</summary>
    public static async Task<string> StartNodePodAsync(IKubeApi api, string ns, string node, string image,
        IProgress<string>? progress = null, Func<TimeSpan, CancellationToken, Task>? delay = null, CancellationToken cancellationToken = default)
    {
        var name = NewName($"node-debugger-{node}");
        progress?.Report($"Creating {name} on {node} ({image})…");
        await api.PostAsync($"/api/v1/namespaces/{Uri.EscapeDataString(ns)}/pods", NodeDebugPod(name, ns, node, image), cancellationToken);

        try
        {
            await WaitAsync(api, ns, name, PodState, progress, delay, cancellationToken);
        }
        catch
        {
            await DeletePodAsync(api, ns, name); // it failed to start: don't leave it behind
            throw;
        }

        return name;
    }

    public static async Task DeletePodAsync(IKubeApi api, string ns, string name)
    {
        try
        {
            await api.DeleteAsync(PodPath(ns, name), """{"kind":"DeleteOptions","apiVersion":"v1","gracePeriodSeconds":0}""");
        }
        catch (KubeApiException e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // already gone
        }
    }

    /// <summary>Where a container is in starting: running, still going (and why), or failed (and why).</summary>
    public enum StartState { Waiting, Running, Failed }

    public static (StartState State, string? Detail) EphemeralState(JsonElement pod, string container) =>
        ContainerState(pod, "ephemeralContainerStatuses", container) ?? (StartState.Waiting, "Waiting for the kubelet…");

    public static (StartState State, string? Detail) PodState(JsonElement pod)
    {
        var phase = pod.TryGetProperty("status", out var status) && status.TryGetProperty("phase", out var p) ? p.GetString() : null;
        if (phase is "Failed" or "Succeeded")
        {
            var message = status.TryGetProperty("message", out var m) ? m.GetString() : null;
            return (StartState.Failed, message ?? $"The pod {phase.ToLowerInvariant()}");
        }

        if (ContainerState(pod, "containerStatuses", "debugger") is { } state)
        {
            return state;
        }

        // not scheduled or admitted yet: the pod's conditions say why (e.g. Unschedulable)
        if (status.ValueKind == JsonValueKind.Object && status.TryGetProperty("conditions", out var conditions))
        {
            foreach (var condition in conditions.EnumerateArray())
            {
                if (condition.TryGetProperty("status", out var s) && s.GetString() == "False" && condition.TryGetProperty("message", out var message))
                {
                    return (StartState.Waiting, message.GetString());
                }
            }
        }

        return (StartState.Waiting, "Waiting for the pod to be scheduled…");
    }

    // these don't get better by waiting
    private static readonly HashSet<string> FatalReasons =
        ["ErrImagePull", "ImagePullBackOff", "InvalidImageName", "ErrImageNeverPull", "CreateContainerError", "CreateContainerConfigError", "RunContainerError"];

    private static (StartState, string?)? ContainerState(JsonElement pod, string statusesField, string container)
    {
        if (!pod.TryGetProperty("status", out var status) || !status.TryGetProperty(statusesField, out var statuses))
        {
            return null;
        }

        foreach (var entry in statuses.EnumerateArray())
        {
            if (!entry.TryGetProperty("name", out var name) || name.GetString() != container || !entry.TryGetProperty("state", out var state))
            {
                continue;
            }

            if (state.TryGetProperty("running", out _))
            {
                return (StartState.Running, null);
            }

            if (state.TryGetProperty("terminated", out var terminated))
            {
                return (StartState.Failed, Describe(terminated, "The container stopped"));
            }

            if (state.TryGetProperty("waiting", out var waiting))
            {
                var reason = waiting.TryGetProperty("reason", out var r) ? r.GetString() : null;
                var detail = Describe(waiting, reason == "ContainerCreating" ? "Pulling the image and starting…" : "Waiting…");
                return (reason is not null && FatalReasons.Contains(reason) ? StartState.Failed : StartState.Waiting, detail);
            }
        }

        return null;
    }

    private static string Describe(JsonElement state, string fallback)
    {
        var reason = state.TryGetProperty("reason", out var r) ? r.GetString() : null;
        var message = state.TryGetProperty("message", out var m) ? m.GetString() : null;
        return (reason, message) switch
        {
            (null, null) => fallback,
            ({ } a, null) => a == "ContainerCreating" ? fallback : a,
            (null, { } b) => b,
            ({ } a, { } b) => $"{a}: {b}"
        };
    }

    private static async Task WaitAsync(IKubeApi api, string ns, string pod, Func<JsonElement, (StartState State, string? Detail)> state,
        IProgress<string>? progress, Func<TimeSpan, CancellationToken, Task>? delay, CancellationToken cancellationToken)
    {
        delay ??= Task.Delay;
        var deadline = DateTimeOffset.UtcNow + StartTimeout;
        while (true)
        {
            var (current, detail) = state(await api.GetAsync(PodPath(ns, pod), cancellationToken));
            switch (current)
            {
                case StartState.Running:
                    return;
                case StartState.Failed:
                    throw new InvalidOperationException(detail ?? "The debug container failed to start.");
            }

            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"The debug container didn't start within {StartTimeout.TotalMinutes:0} minutes{(detail is null ? "" : $" ({detail})")}.");
            }

            if (detail is not null)
            {
                progress?.Report(detail);
            }

            await delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
    }

    private static string PodPath(string ns, string pod) => $"/api/v1/namespaces/{Uri.EscapeDataString(ns)}/pods/{Uri.EscapeDataString(pod)}";
}

/// <summary>The images offered for debug shells (Settings → Debug image).</summary>
public static class DebugImages
{
    /// <summary>A Docker Official Image: tiny, with sh, wget, nslookup, ps, top.</summary>
    public const string Busybox = "busybox:1.37";

    /// <summary>A Docker Official Image with a package manager: <c>apk add curl bind-tools tcpdump</c> as needed.</summary>
    public const string Alpine = "alpine:3.21";

    /// <summary>The image to run for a setting of "busybox", "alpine" or "custom" (with <paramref name="custom"/>).</summary>
    public static string Resolve(string? choice, string? custom) => choice switch
    {
        "alpine" => Alpine,
        "custom" when !string.IsNullOrWhiteSpace(custom) => custom.Trim(),
        _ => Busybox
    };
}
