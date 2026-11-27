using System.Text.Json;

namespace KubePilot.Resources;

/// <summary>
/// Kubernetes label selectors: either a plain map (Services, ReplicationControllers) or a LabelSelector
/// with matchLabels/matchExpressions (Deployments, Jobs, ...). An empty selector matches nothing here,
/// because for "which pods does this own?" an empty selector would mean "everything", which is never useful.
/// </summary>
public static class LabelSelector
{
    /// <summary>The pod selector of a workload or Service, if its kind has one.</summary>
    public static JsonElement? PodSelectorOf(KubeObject item) => (Group(item.ApiVersion), item.Kind) switch
    {
        ("apps", "Deployment" or "ReplicaSet" or "StatefulSet" or "DaemonSet") => item.Get("spec", "selector"),
        ("batch", "Job") => item.Get("spec", "selector"),
        ("", "Service" or "ReplicationController") => item.Get("spec", "selector"),
        _ => null
    };

    public static bool Matches(JsonElement selector, IReadOnlyDictionary<string, string> labels)
    {
        if (selector.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var structured = selector.TryGetProperty("matchLabels", out _) || selector.TryGetProperty("matchExpressions", out _);
        var matchLabels = structured
            ? selector.TryGetProperty("matchLabels", out var ml) && ml.ValueKind == JsonValueKind.Object ? ml : default
            : selector;
        var expressions = structured && selector.TryGetProperty("matchExpressions", out var me) && me.ValueKind == JsonValueKind.Array
            ? me.EnumerateArray().ToList()
            : [];

        var requirements = 0;

        if (matchLabels.ValueKind == JsonValueKind.Object)
        {
            foreach (var label in matchLabels.EnumerateObject())
            {
                requirements++;
                if (!labels.TryGetValue(label.Name, out var value) || value != label.Value.GetString())
                {
                    return false;
                }
            }
        }

        foreach (var expression in expressions)
        {
            requirements++;
            var key = expression.TryGetProperty("key", out var k) ? k.GetString() ?? "" : "";
            var op = expression.TryGetProperty("operator", out var o) ? o.GetString() : null;
            var values = expression.TryGetProperty("values", out var v) && v.ValueKind == JsonValueKind.Array
                ? v.EnumerateArray().Select(x => x.GetString()).ToHashSet()
                : [];
            var has = labels.TryGetValue(key, out var actual);

            var ok = op switch
            {
                "In" => has && values.Contains(actual),
                "NotIn" => !has || !values.Contains(actual),
                "Exists" => has,
                "DoesNotExist" => !has,
                _ => false
            };

            if (!ok)
            {
                return false;
            }
        }

        return requirements > 0;
    }

    private static string Group(string? apiVersion) =>
        apiVersion is not null && apiVersion.Contains('/') ? apiVersion[..apiVersion.IndexOf('/')] : string.Empty;
}
