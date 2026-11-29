namespace KubeKeel.Services;

/// <summary>
/// YAML handed to Apply YAML from elsewhere (an Insights fix that creates an object), to review there before applying.
/// Too long for a query string; Apply YAML takes it once on arrival.
/// </summary>
public sealed class ApplyYamlDraft
{
    private (string Yaml, string Title)? _pending;

    public void Set(string yaml, string title) => _pending = (yaml, title);

    /// <summary>The pending YAML, once (null when there's none).</summary>
    public (string Yaml, string Title)? Take()
    {
        var pending = _pending;
        _pending = null;
        return pending;
    }
}
