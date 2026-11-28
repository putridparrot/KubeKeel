using System.Text.Json;
using KubePilot.Api;
using KubePilot.Resources;

namespace KubePilot.Streaming;

/// <summary>A port that can be forwarded on an object.</summary>
/// <param name="Port">The port as the user knows it (the Service port for a Service; the container port otherwise).</param>
/// <param name="TargetPort">For a Service: its targetPort (a number or a named container port).</param>
public sealed record ForwardablePort(int Port, string? Name, string Protocol, string? TargetPort = null)
{
    public string Label => Name is null ? $"{Port}/{Protocol}" : $"{Port}/{Protocol} ({Name})";
}

/// <summary>
/// Finds forwardable ports and resolves an object (Pod, Service or workload) to the pod and pod port that actually
/// receive the connection, the way kubectl port-forward does for svc/ and deploy/ targets.
/// </summary>
public static class PortForwardTargets
{
    public static bool CanForward(KubeObject item) =>
        item is { Kind: "Pod", ApiVersion: "v1" } || LabelSelector.PodSelectorOf(item) is not null;

    /// <summary>The object as kubectl port-forward names it, e.g. "svc/web" or "deploy/api".</summary>
    public static string TargetOf(KubeObject item)
    {
        var kind = item.Kind switch
        {
            "Pod" => "pod",
            "Service" => "svc",
            "Deployment" => "deploy",
            "StatefulSet" => "sts",
            "DaemonSet" => "ds",
            "ReplicaSet" => "rs",
            var other => other?.ToLowerInvariant() ?? "object"
        };
        return $"{kind}/{item.Name}";
    }

    /// <summary>The equivalent kubectl command (shown so users can learn or reproduce it).</summary>
    public static string Kubectl(string context, string ns, string target, int localPort, int remotePort) =>
        $"kubectl port-forward --context {context} -n {ns} {target} {(localPort == 0 ? "" : localPort.ToString())}:{remotePort}";

    /// <summary>
    /// A sensible local port for a remote one: the same port, unless it's privileged (below 1024, which needs root on
    /// Linux and macOS), in which case 8000 + port (80 becomes 8080).
    /// </summary>
    public static int SuggestLocalPort(int remotePort) => remotePort >= 1024 ? remotePort : 8000 + remotePort;

    /// <summary>The TCP ports declared on the object (port-forward only supports TCP).</summary>
    public static IReadOnlyList<ForwardablePort> PortsOf(KubeObject item)
    {
        if (item is { Kind: "Service", ApiVersion: "v1" })
        {
            return item.GetArray("spec", "ports")
                .Select(p => new ForwardablePort(
                    Int(p, "port") ?? 0, Str(p, "name"), Str(p, "protocol") ?? "TCP",
                    p.TryGetProperty("targetPort", out var target) ? (target.ValueKind == JsonValueKind.Number ? target.GetRawText() : target.GetString()) : null))
                .Where(p => p.Port > 0 && p.Protocol == "TCP")
                .ToList();
        }

        var containers = item is { Kind: "Pod" }
            ? item.GetArray("spec", "containers")
            : item.GetArray("spec", "template", "spec", "containers");

        return containers
            .SelectMany(c => c.TryGetProperty("ports", out var ports) && ports.ValueKind == JsonValueKind.Array ? ports.EnumerateArray() : Enumerable.Empty<JsonElement>())
            .Select(p => new ForwardablePort(Int(p, "containerPort") ?? 0, Str(p, "name"), Str(p, "protocol") ?? "TCP"))
            .Where(p => p.Port > 0 && p.Protocol == "TCP")
            .DistinctBy(p => p.Port)
            .ToList();
    }

    /// <summary>
    /// The pod and pod port for one connection. A pod resolves to itself; a Service or workload to one of its
    /// running, ready pods (re-resolved per connection, so a forward survives pod restarts).
    /// </summary>
    /// <exception cref="InvalidOperationException">No suitable pod, or a named target port no container declares.</exception>
    public static async Task<(string Pod, int Port)> ResolveAsync(IKubeApi api, KubeObject item, ForwardablePort port,
        CancellationToken cancellationToken = default)
    {
        if (item is { Kind: "Pod", ApiVersion: "v1" })
        {
            return (item.Name, port.Port);
        }

        var selector = LabelSelector.PodSelectorOf(item)
                       ?? throw new InvalidOperationException($"{item.Kind} {item.Name} has no pod selector.");
        var ns = item.Namespace ?? "default";
        var list = await api.GetAsync($"/api/v1/namespaces/{Uri.EscapeDataString(ns)}/pods", cancellationToken);
        var pods = list.TryGetProperty("items", out var items)
            ? items.EnumerateArray().Select(e => new KubeObject(e, "Pod", "v1"))
                .Where(p => p.DeletionTimestamp is null && LabelSelector.Matches(selector, p.Labels))
                .ToList()
            : [];

        var pod = pods.Where(IsReady).OrderBy(p => p.CreationTimestamp).FirstOrDefault()
                  ?? pods.FirstOrDefault(p => p.GetString("status", "phase") == "Running")
                  ?? throw new InvalidOperationException($"No running pod matches {item.Kind} {item.Name}'s selector.");

        return (pod.Name, PodPort(pod, port));
    }

    /// <summary>Maps a (Service) port to the pod's port: the numeric or named targetPort, else the port itself.</summary>
    public static int PodPort(KubeObject pod, ForwardablePort port)
    {
        if (port.TargetPort is null)
        {
            return port.Port;
        }

        if (int.TryParse(port.TargetPort, out var number))
        {
            return number;
        }

        var named = pod.GetArray("spec", "containers")
            .SelectMany(c => c.TryGetProperty("ports", out var ports) && ports.ValueKind == JsonValueKind.Array ? ports.EnumerateArray() : Enumerable.Empty<JsonElement>())
            .FirstOrDefault(p => Str(p, "name") == port.TargetPort);

        return named.ValueKind == JsonValueKind.Object && Int(named, "containerPort") is { } containerPort
            ? containerPort
            : throw new InvalidOperationException($"Pod {pod.Name} has no container port named '{port.TargetPort}'.");
    }

    public static bool IsReady(KubeObject pod) =>
        pod.GetString("status", "phase") == "Running" &&
        pod.GetArray("status", "conditions").Any(c => Str(c, "type") == "Ready" && Str(c, "status") == "True");

    private static string? Str(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.TryGetInt32(out var i) ? i : null;
}
