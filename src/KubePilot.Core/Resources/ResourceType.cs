namespace KubePilot.Resources;

/// <summary>
/// A kind of resource the API server serves (from discovery), e.g. pods in core/v1 or deployments in apps/v1.
/// </summary>
public sealed record ResourceType
{
    /// <summary>The API group; empty for the core group.</summary>
    public required string Group { get; init; }
    public required string Version { get; init; }
    public required string Kind { get; init; }

    /// <summary>The plural resource name used in URLs, e.g. "pods".</summary>
    public required string Plural { get; init; }
    public string? Singular { get; init; }
    public bool Namespaced { get; init; }
    public IReadOnlyList<string> Verbs { get; init; } = [];
    public IReadOnlyList<string> ShortNames { get; init; } = [];
    public IReadOnlyList<string> Categories { get; init; } = [];

    public bool IsCore => Group.Length == 0;
    public string GroupVersion => IsCore ? Version : $"{Group}/{Version}";
    public bool CanList => Verbs.Contains("list");
    public bool CanWatch => Verbs.Contains("watch");

    /// <summary>The group as used in KubePilot routes ("core" stands in for the empty core group).</summary>
    public string RouteGroup => IsCore ? CoreRouteGroup : Group;
    public const string CoreRouteGroup = "core";

    public string RoutePath => $"/r/{RouteGroup}/{Version}/{Plural}";

    private string ApiPrefix => IsCore ? $"/api/{Version}" : $"/apis/{Group}/{Version}";

    /// <summary>The collection URL, scoped to a namespace when the type is namespaced and one is given.</summary>
    public string ListPath(string? ns = null) =>
        Namespaced && !string.IsNullOrEmpty(ns)
            ? $"{ApiPrefix}/namespaces/{Uri.EscapeDataString(ns)}/{Plural}"
            : $"{ApiPrefix}/{Plural}";

    /// <summary>The URL of one object of this type.</summary>
    public string ObjectPath(string? ns, string name) =>
        $"{ListPath(Namespaced ? ns : null)}/{Uri.EscapeDataString(name)}";

    /// <summary>The name kubectl accepts for this type, qualified with the group when not core (e.g. "deployments.apps").</summary>
    public string KubectlName => IsCore ? Plural : $"{Plural}.{Group}";

    /// <summary>A display title, e.g. "Pods" or "Custom Resource Definitions".</summary>
    public string Title => Pluralize(Humanize(Kind));

    private static string Pluralize(string words) => words switch
    {
        _ when words.EndsWith("ss", StringComparison.Ordinal) => words + "es",          // Ingress, IngressClass
        _ when words.EndsWith("us", StringComparison.Ordinal) => words + "es",          // ComponentStatus
        _ when words.EndsWith('s') => words,                                             // Endpoints
        _ when words.Length > 1 && words.EndsWith('y') && !"aeiou".Contains(words[^2]) => words[..^1] + "ies", // NetworkPolicy
        _ => words + "s"
    };

    private static string Humanize(string kind)
    {
        var builder = new System.Text.StringBuilder(kind.Length + 8);
        for (var i = 0; i < kind.Length; i++)
        {
            var c = kind[i];
            // split "CustomResourceDefinition" into words, but keep acronyms like "CSI" or "API" together
            var startsWord = i > 0 && char.IsUpper(c) &&
                             (char.IsLower(kind[i - 1]) || (i + 1 < kind.Length && char.IsLower(kind[i + 1]) && char.IsUpper(kind[i - 1])));
            if (startsWord)
            {
                builder.Append(' ');
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    /// <summary>Matches a route's group/version/plural (case-insensitive, "core" = the core group).</summary>
    public bool Matches(string routeGroup, string version, string plural) =>
        string.Equals(RouteGroup, routeGroup, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Version, version, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Plural, plural, StringComparison.OrdinalIgnoreCase);
}
