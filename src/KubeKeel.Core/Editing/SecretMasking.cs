using System.Text.Json;
using System.Text.Json.Nodes;
using KubeKeel.Resources;

namespace KubeKeel.Editing;

/// <summary>
/// A Secret with its values hidden, for showing its YAML without showing what's in it: every <c>data</c> and
/// <c>stringData</c> value replaced (the keys kept, as they're useful: "does it have tls.crt?"), and kubectl's
/// last-applied annotation too, which holds a copy of the values (plain base64 is no protection).
/// </summary>
public static class SecretMasking
{
    public const string Mask = "••••••";

    private const string LastApplied = "kubectl.kubernetes.io/last-applied-configuration";

    public static bool IsSecret(KubeObject item) => item.Kind == "Secret";

    /// <summary>The object with its values masked; anything but a Secret comes back as it is.</summary>
    public static KubeObject Masked(KubeObject item)
    {
        if (!IsSecret(item) || JsonNode.Parse(item.Json.GetRawText()) is not JsonObject node)
        {
            return item;
        }

        foreach (var field in new[] { "data", "stringData" })
        {
            if (node[field] is JsonObject values)
            {
                foreach (var key in values.Select(v => v.Key).ToList())
                {
                    values[key] = Mask;
                }
            }
        }

        if (node["metadata"] is JsonObject { } metadata && metadata["annotations"] is JsonObject annotations && annotations.ContainsKey(LastApplied))
        {
            annotations[LastApplied] = $"{Mask} (hidden: it holds a copy of the values)";
        }

        using var document = JsonDocument.Parse(node.ToJsonString());
        return new KubeObject(document.RootElement.Clone(), item.Kind, item.ApiVersion);
    }
}
