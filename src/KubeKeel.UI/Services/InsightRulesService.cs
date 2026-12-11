using KubeKeel.Insights;
using KubeKeel.Settings;

namespace KubeKeel.Services;

/// <summary>
/// The insight rules: built-in, plus the user's (~/.kubekeel/insights), less any turned off in settings. Loaded once
/// and shared by the Insights page and the details drawer; <see cref="Reload"/> picks up edited files.
/// </summary>
public sealed class InsightRulesService(ISettingsService settings)
{
    public static string Folder => AppIdentity.DataFile("insights");
    public static string DisplayFolder => AppIdentity.DisplayPath("insights");

    private InsightRules.LoadResult? _loaded;

    private InsightRules.LoadResult Loaded => _loaded ??= InsightRules.Load(Folder);

    /// <summary>Raised when the rules change (reloaded, or one turned off or on).</summary>
    public event EventHandler? Changed;

    /// <summary>Every rule, turned off or not.</summary>
    public IReadOnlyList<InsightRule> All => Loaded.Rules;

    private IReadOnlyList<InsightRule>? _builtIn;

    /// <summary>The built-in rules as shipped, including any the user's files replace.</summary>
    public IReadOnlyList<InsightRule> BuiltIn => _builtIn ??= InsightRules.Load(null).Rules;

    /// <summary>The rules that are on.</summary>
    public IReadOnlyList<InsightRule> Enabled => Loaded.Rules.Where(r => !settings.Current.DisabledInsights.Contains(r.Id)).ToList();

    /// <summary>Files in the user's folder that couldn't be read.</summary>
    public IReadOnlyList<string> Errors => Loaded.Errors;

    public bool IsEnabled(string id) => !settings.Current.DisabledInsights.Contains(id);

    public void Reload()
    {
        _loaded = InsightRules.Load(Folder);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetEnabled(string id, bool enabled)
    {
        settings.Update(s => s with
        {
            DisabledInsights = enabled ? s.DisabledInsights.Where(d => d != id).ToList() : s.DisabledInsights.Append(id).Distinct().ToList()
        });
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
