namespace KubeKeel.Resources;

/// <summary>The map's columns, left to right: how traffic and ownership flow.</summary>
public enum MapColumn
{
    Ingress,
    Service,
    Workload,
    ReplicaSet,
    Pod
}

/// <summary>A box on the map: an object (or, for many pods, a "+N more" box standing for the rest) and its health.</summary>
/// <param name="More">For a "+N more pods" box: how many pods it stands for (its <see cref="Item"/> is the first).</param>
public sealed record MapNode(string Id, MapColumn Column, KubeObject Item, HealthLevel Level, string? Reason, int More = 0)
{
    public string Kind => Item.Kind ?? "";
}

public sealed record MapEdge(string From, string To);

/// <summary>What connects to what in a namespace: Ingress → Service → Deployment → ReplicaSet → Pods (Headlamp's Map, k9s xray).</summary>
public sealed record ResourceMapGraph(IReadOnlyList<MapNode> Nodes, IReadOnlyList<MapEdge> Edges)
{
    /// <summary>The part of the map connected to <paramref name="id"/> (both ways): one app's chain, for its details panel.</summary>
    public ResourceMapGraph Around(string id)
    {
        var neighbours = Edges.SelectMany(e => new[] { (e.From, e.To), (From: e.To, To: e.From) })
            .ToLookup(p => p.From, p => p.To);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        if (Nodes.Any(n => n.Id == id))
        {
            seen.Add(id);
            queue.Enqueue(id);
        }

        while (queue.TryDequeue(out var next))
        {
            foreach (var other in neighbours[next])
            {
                if (seen.Add(other))
                {
                    queue.Enqueue(other);
                }
            }
        }

        return new(Nodes.Where(n => seen.Contains(n.Id)).ToList(), Edges.Where(e => seen.Contains(e.From) && seen.Contains(e.To)).ToList());
    }
}

/// <summary>
/// Builds the map from a namespace's lists. Ingresses point at Services (their backends); a Service points at the
/// workload its pods belong to (found through the pods' owners: a Deployment's pods are its ReplicaSet's); workloads at
/// their ReplicaSets and pods. Each box has its health, so where a chain breaks shows. Old ReplicaSets with no pods are
/// left out, and past <see cref="MaxPods"/> a parent's pods fold into a "+N more" box.
/// </summary>
public static class ResourceMap
{
    public const int MaxPods = 6;

    public static string IdOf(KubeObject item) => $"{item.Kind}/{item.Namespace}/{item.Name}";

    public static ResourceMapGraph Build(
        IEnumerable<KubeObject> ingresses,
        IEnumerable<KubeObject> services,
        IEnumerable<KubeObject> workloads,
        IEnumerable<KubeObject> replicaSets,
        IEnumerable<KubeObject> pods,
        DateTimeOffset now)
    {
        // completed pods (a CronJob's finished runs) are history, not part of what serves or runs now
        var podList = pods.Where(p => p.DeletionTimestamp is null && p.GetString("status", "phase") != "Succeeded").ToList();
        var byUid = new Dictionary<string, KubeObject>(StringComparer.Ordinal);
        var workloadList = workloads.ToList();
        var replicaSetList = replicaSets.ToList();
        foreach (var item in workloadList.Concat(replicaSetList))
        {
            if (item.Uid is { } uid)
            {
                byUid[uid] = item;
            }
        }

        var nodes = new Dictionary<string, MapNode>(StringComparer.Ordinal);
        var edges = new HashSet<MapEdge>();

        MapNode Add(KubeObject item, MapColumn column, Health health)
        {
            var id = IdOf(item);
            return nodes.TryGetValue(id, out var existing) ? existing : nodes[id] = new MapNode(id, column, item, health.Level, health.Reason);
        }

        // ---------- ownership: workload → ReplicaSet → pod ----------

        // a ReplicaSet is shown while it has pods or wants some (an old one, scaled to 0 and empty, is history)
        var replicaSetPods = podList.GroupBy(p => OwnerUid(p, "ReplicaSet")).Where(g => g.Key is not null).ToDictionary(g => g.Key!, g => g.Count(), StringComparer.Ordinal);
        bool Shown(KubeObject rs) => (rs.Uid is { } uid && replicaSetPods.ContainsKey(uid)) || (rs.GetInt64("spec", "replicas") ?? 0) > 0;

        foreach (var workload in workloadList)
        {
            Add(workload, MapColumn.Workload, ResourceHealth.Of(workload, now));
        }

        foreach (var rs in replicaSetList.Where(Shown))
        {
            var node = Add(rs, MapColumn.ReplicaSet, ResourceHealth.Of(rs, now));
            if (OwnerUid(rs, "Deployment") is { } owner && byUid.TryGetValue(owner, out var deployment))
            {
                edges.Add(new MapEdge(IdOf(deployment), node.Id));
            }
        }

        // pods, under the nearest owner shown; past MaxPods a parent's pods fold into one "+N more" box (worst health first)
        var podParent = new Dictionary<KubeObject, string?>(ReferenceEqualityComparer.Instance);
        foreach (var pod in podList)
        {
            podParent[pod] = OwnerUid(pod, null) is { } uid && byUid.TryGetValue(uid, out var owner) && nodes.ContainsKey(IdOf(owner)) ? IdOf(owner) : null;
        }

        foreach (var group in podList.GroupBy(p => podParent[p] ?? $"pod:{p.Name}"))
        {
            var ordered = group.Select(p => (Pod: p, Health: ResourceHealth.Of(p, now)))
                .OrderByDescending(p => (int)p.Health.Level).ThenBy(p => p.Pod.Name, StringComparer.Ordinal).ToList();
            var shown = ordered.Count > MaxPods ? ordered.Take(MaxPods - 1).ToList() : ordered;
            foreach (var (pod, health) in shown)
            {
                var node = Add(pod, MapColumn.Pod, health);
                if (podParent[pod] is { } parent)
                {
                    edges.Add(new MapEdge(parent, node.Id));
                }
            }

            if (ordered.Count > shown.Count && podParent[ordered[0].Pod] is { } parentId)
            {
                var rest = ordered.Skip(shown.Count).ToList();
                var worst = rest.MaxBy(p => (int)p.Health.Level);
                var more = new MapNode($"more:{parentId}", MapColumn.Pod, rest[0].Pod, worst.Health.Level,
                    worst.Health.Level == HealthLevel.Ok ? null : worst.Health.Reason, rest.Count);
                nodes[more.Id] = more;
                edges.Add(new MapEdge(parentId, more.Id));
            }
        }

        // ---------- traffic: Service → what its pods belong to ----------

        foreach (var service in services)
        {
            var selected = LabelSelector.PodSelectorOf(service) is { } selector
                ? podList.Where(p => LabelSelector.Matches(selector, p.Labels)).ToList()
                : [];
            var ready = selected.Count(p => ClusterOverview.Classify(p, out _) == PodHealth.Running);
            var health = service.GetString("spec", "type") == "ExternalName" || LabelSelector.PodSelectorOf(service) is null
                ? Health.Ok // no selector: endpoints are managed by hand, or it points outside the cluster
                : selected.Count == 0 ? new Health(HealthLevel.Warning, "no pods match its selector")
                : ready == 0 ? new Health(HealthLevel.Problem, $"none of its {selected.Count} pods are ready")
                : Health.Ok;
            var node = Add(service, MapColumn.Service, health);

            // the top of each pod's ownership chain that's on the map: the Deployment rather than its ReplicaSet
            foreach (var target in selected.Select(p => Top(p, podParent, nodes, byUid)).Distinct())
            {
                edges.Add(new MapEdge(node.Id, target));
            }
        }

        // ---------- Ingress → Service ----------

        var serviceIds = nodes.Values.Where(n => n.Column == MapColumn.Service).ToDictionary(n => n.Item.Name, n => n.Id, StringComparer.Ordinal);
        foreach (var ingress in ingresses)
        {
            var backends = Backends(ingress).Distinct(StringComparer.Ordinal).ToList();
            var missing = backends.Where(b => !serviceIds.ContainsKey(b)).ToList();
            var node = Add(ingress, MapColumn.Ingress, missing.Count == 0
                ? Health.Ok
                : new Health(HealthLevel.Problem, $"its backend {(missing.Count == 1 ? "Service" : "Services")} {string.Join(", ", missing)} {(missing.Count == 1 ? "doesn't" : "don't")} exist"));
            foreach (var backend in backends.Where(serviceIds.ContainsKey))
            {
                edges.Add(new MapEdge(node.Id, serviceIds[backend]));
            }
        }

        return new ResourceMapGraph(
            nodes.Values.OrderBy(n => n.Column).ThenBy(n => n.Item.Name, StringComparer.Ordinal).ToList(),
            edges.ToList());
    }

    // the highest owner of a pod that's on the map (Deployment over ReplicaSet), else the pod itself
    private static string Top(KubeObject pod, Dictionary<KubeObject, string?> podParent, Dictionary<string, MapNode> nodes,
        Dictionary<string, KubeObject> byUid)
    {
        if (podParent[pod] is not { } parent)
        {
            return IdOf(pod);
        }

        var item = nodes[parent].Item;
        while (OwnerUid(item, null) is { } uid && byUid.TryGetValue(uid, out var owner) && nodes.ContainsKey(IdOf(owner)))
        {
            item = owner;
        }

        return IdOf(item);
    }

    // the controller owner's uid (of a given kind, if asked)
    private static string? OwnerUid(KubeObject item, string? kind) =>
        item.GetArray("metadata", "ownerReferences")
            .Where(o => o.TryGetProperty("controller", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.True)
            .Where(o => kind is null || RelatedObjects.Str(o, "kind") == kind)
            .Select(o => RelatedObjects.Str(o, "uid"))
            .FirstOrDefault(u => u is not null);

    // the Services an Ingress sends traffic to: each rule's paths, and its default backend
    private static IEnumerable<string> Backends(KubeObject ingress)
    {
        if (ingress.GetString("spec", "defaultBackend", "service", "name") is { } fallback)
        {
            yield return fallback;
        }

        foreach (var rule in ingress.GetArray("spec", "rules"))
        {
            if (rule.TryGetProperty("http", out var http))
            {
                foreach (var path in RelatedObjects.Array(http, "paths"))
                {
                    if (RelatedObjects.Str(path, "backend", "service", "name") is { } name)
                    {
                        yield return name;
                    }
                }
            }
        }
    }
}
