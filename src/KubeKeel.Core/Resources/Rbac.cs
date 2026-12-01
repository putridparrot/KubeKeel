using System.Text.Json;

namespace KubeKeel.Resources;

/// <summary>Who a binding grants to: a User, a Group, or a ServiceAccount (with its namespace).</summary>
public sealed record RbacSubject(string Kind, string Name, string? Namespace = null)
{
    public string Label => Kind == "ServiceAccount" ? $"{Namespace}/{Name}" : Name;

    /// <summary>
    /// The groups this subject is in by Kubernetes' own rules (so a binding to one of them applies to it): every
    /// service account is in system:serviceaccounts and its namespace's system:serviceaccounts:&lt;ns&gt;, and everyone
    /// signed in is in system:authenticated. A user's other groups come from how they sign in, which RBAC can't see.
    /// </summary>
    public IEnumerable<RbacSubject> ImpliedGroups() => Kind switch
    {
        "ServiceAccount" => [new("Group", "system:serviceaccounts"), new("Group", $"system:serviceaccounts:{Namespace}"), new("Group", "system:authenticated")],
        "User" => [new("Group", "system:authenticated")],
        _ => []
    };
}

/// <summary>One rule of a Role or ClusterRole: these verbs, on these resources in these API groups (optionally only these names).</summary>
public sealed record RbacRule(IReadOnlyList<string> Verbs, IReadOnlyList<string> ApiGroups, IReadOnlyList<string> Resources, IReadOnlyList<string> ResourceNames)
{
    public string Summary =>
        $"{string.Join(", ", Verbs)} on {(Resources.Count == 0 ? "(no resources)" : string.Join(", ", Resources))}" +
        (ApiGroups.Count > 0 && !(ApiGroups.Count == 1 && ApiGroups[0] == "") ? $" ({string.Join(", ", ApiGroups.Select(g => g.Length == 0 ? "core" : g))})" : "") +
        (ResourceNames.Count > 0 ? $" named {string.Join(", ", ResourceNames)}" : "");

    /// <summary>
    /// Whether it allows <paramref name="verb"/> on <paramref name="resource"/> ("pods", or a subresource "pods/log") in
    /// <paramref name="group"/> ("" for core), for the object <paramref name="name"/>. With no name (any object, or a
    /// list), a rule limited to resourceNames doesn't allow it, as with the API server.
    /// </summary>
    public bool Allows(string verb, string group, string resource, string? name)
    {
        if (!Verbs.Any(v => v == "*" || v == verb) || !ApiGroups.Any(g => g == "*" || g == group))
        {
            return false;
        }

        var (main, sub) = resource.Split('/', 2) is [var m, var s] ? (m, s) : (resource, (string?)null);
        var resourceMatches = Resources.Any(r =>
            r == "*" || r == resource ||
            (sub is not null && (r == $"{main}/*" || r == $"*/{sub}")));
        if (!resourceMatches)
        {
            return false;
        }

        return ResourceNames.Count == 0 || (name is not null && ResourceNames.Contains(name));
    }
}

/// <summary>What a binding grants: a subject gets a role's rules, in a namespace or (a ClusterRoleBinding) everywhere.</summary>
/// <param name="Namespace">Where it applies: the RoleBinding's namespace; null for cluster-wide.</param>
/// <param name="Role">The role, or null when the binding names one that doesn't exist (it grants nothing then).</param>
public sealed record RbacGrant(RbacSubject Subject, KubeObject Binding, string RoleKind, string RoleName, KubeObject? Role, string? Namespace, IReadOnlyList<RbacRule> Rules)
{
    public string Scope => Namespace is null ? "cluster-wide" : $"in {Namespace}";
    public string BindingLabel => $"{Binding.Kind} {(Binding.Namespace is { } ns ? $"{ns}/" : "")}{Binding.Name}";
}

/// <summary>An answer, with what gives it: the grants (binding → role → rule) that allow it, or none.</summary>
public sealed record RbacAnswer(bool Allowed, IReadOnlyList<(RbacGrant Grant, RbacRule Rule)> Because);

/// <summary>
/// RBAC as data: who can do what, worked out from Roles, ClusterRoles, RoleBindings and ClusterRoleBindings the way
/// the API server's RBAC authorizer does (wildcards, subresources, resource names; a RoleBinding to a ClusterRole only
/// in its own namespace; a service account's built-in groups). Only RBAC: other authorizers (webhooks, Node) and a
/// user's sign-in groups can't be seen, so "not allowed" here means "not by RBAC".
/// </summary>
public sealed class RbacModel
{
    private RbacModel(IReadOnlyList<RbacGrant> grants) => Grants = grants;

    public IReadOnlyList<RbacGrant> Grants { get; }

    public static RbacModel Build(IEnumerable<KubeObject> roles, IEnumerable<KubeObject> clusterRoles,
        IEnumerable<KubeObject> roleBindings, IEnumerable<KubeObject> clusterRoleBindings)
    {
        var roleByKey = roles.ToDictionary(r => $"{r.Namespace}/{r.Name}", StringComparer.Ordinal);
        var clusterRoleByName = clusterRoles.ToDictionary(r => r.Name, StringComparer.Ordinal);
        var grants = new List<RbacGrant>();

        void Add(KubeObject binding, string? ns)
        {
            var kind = binding.GetString("roleRef", "kind") ?? "";
            var name = binding.GetString("roleRef", "name") ?? "";
            var role = kind == "ClusterRole" ? clusterRoleByName.GetValueOrDefault(name)
                : kind == "Role" ? roleByKey.GetValueOrDefault($"{binding.Namespace}/{name}")
                : null;
            var rules = role is null ? [] : Rules(role);
            foreach (var subject in binding.GetArray("subjects"))
            {
                var subjectKind = Str(subject, "kind");
                var subjectName = Str(subject, "name");
                if (subjectKind is null || subjectName is null)
                {
                    continue;
                }

                // a ServiceAccount subject without a namespace means the binding's own
                var subjectNs = subjectKind == "ServiceAccount" ? Str(subject, "namespace") ?? binding.Namespace : null;
                grants.Add(new RbacGrant(new RbacSubject(subjectKind, subjectName, subjectNs), binding, kind, name, role, ns, rules));
            }
        }

        foreach (var binding in clusterRoleBindings)
        {
            Add(binding, null);
        }

        foreach (var binding in roleBindings)
        {
            Add(binding, binding.Namespace);
        }

        return new RbacModel(grants);
    }

    /// <summary>
    /// The subjects with access in <paramref name="ns"/> (its RoleBindings, and every ClusterRoleBinding), or anywhere
    /// with a null namespace, each with what they're granted. Built-in system subjects (system:*) last.
    /// </summary>
    public IReadOnlyList<(RbacSubject Subject, IReadOnlyList<RbacGrant> Grants)> Subjects(string? ns) =>
        Grants.Where(g => ns is null || g.Namespace is null || g.Namespace == ns)
            .GroupBy(g => g.Subject)
            .Select(g => (g.Key, (IReadOnlyList<RbacGrant>)g.ToList()))
            .OrderBy(s => s.Key.Name.StartsWith("system:", StringComparison.Ordinal))
            .ThenBy(s => s.Key.Kind, StringComparer.Ordinal)
            .ThenBy(s => s.Key.Label, StringComparer.Ordinal)
            .ToList();

    /// <summary>What applies to <paramref name="subject"/> in <paramref name="ns"/> (null: cluster-scoped requests), its implied groups' grants too.</summary>
    public IEnumerable<RbacGrant> GrantsFor(RbacSubject subject, string? ns)
    {
        var who = subject.ImpliedGroups().Prepend(subject).ToHashSet();
        return Grants.Where(g => who.Contains(g.Subject) && (g.Namespace is null || g.Namespace == ns));
    }

    /// <summary>Can <paramref name="subject"/> do it? With the grants that allow it.</summary>
    /// <param name="ns">The namespace of the request; null for cluster-scoped resources (nodes) or all namespaces.</param>
    public RbacAnswer Can(RbacSubject subject, string verb, string group, string resource, string? ns, string? name = null)
    {
        var because = GrantsFor(subject, ns)
            .SelectMany(g => g.Rules.Where(r => r.Allows(verb, group, resource, name)).Select(r => (g, r)))
            .ToList();
        return new RbacAnswer(because.Count > 0, because);
    }

    /// <summary>Who can do it (by RBAC), with the grant and rule that lets each.</summary>
    public IReadOnlyList<(RbacSubject Subject, RbacGrant Grant, RbacRule Rule)> WhoCan(string verb, string group, string resource, string? ns, string? name = null) =>
        Grants.Where(g => g.Namespace is null || g.Namespace == ns)
            .SelectMany(g => g.Rules.Where(r => r.Allows(verb, group, resource, name)).Select(r => (g.Subject, g, r)))
            .OrderBy(x => x.Subject.Name.StartsWith("system:", StringComparison.Ordinal))
            .ThenBy(x => x.Subject.Label, StringComparer.Ordinal)
            .ToList();

    private static IReadOnlyList<RbacRule> Rules(KubeObject role) =>
        role.GetArray("rules").Select(r => new RbacRule(List(r, "verbs"), List(r, "apiGroups"), List(r, "resources"), List(r, "resourceNames")))
            .Where(r => r.Resources.Count > 0) // nonResourceURLs-only rules ("/healthz") aren't about objects
            .ToList();

    private static IReadOnlyList<string> List(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList()
            : [];

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
