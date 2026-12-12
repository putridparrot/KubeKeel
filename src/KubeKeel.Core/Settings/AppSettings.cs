using System.Text.Json;
using KubeKeel.Clusters;
using KubeKeel.Insights;
using System.Text.Json.Serialization;

namespace KubeKeel.Settings;

public enum ThemeMode
{
    /// <summary>Follow the operating system's light/dark setting.</summary>
    System,
    Light,
    Dark
}

/// <summary>What the details drawer does when you switch to another resource type.</summary>
public enum DrawerOnTypeChange
{
    Close,

    /// <summary>Keep showing (live) the object last looked at, until it's closed or another object is picked.</summary>
    KeepLast
}

/// <summary>User preferences. New settings need a default here so older settings files still load.</summary>
public sealed record AppSettings
{
    public ThemeMode Theme { get; init; } = ThemeMode.System;

    public DrawerOnTypeChange DrawerOnTypeChange { get; init; } = DrawerOnTypeChange.Close;

    /// <summary>
    /// Opening a resource list (from Search, a link, an event...) expands its group in the navigation and scrolls it
    /// into view, like VS Code's "Auto Reveal".
    /// </summary>
    public bool RevealInNavigation { get; init; } = true;

    /// <summary>Labels beside the header's page buttons (Overview, Events...); off: icons only, named on hover.</summary>
    public bool ShowHeaderLabels { get; init; } = true;

    /// <summary>Ask GitHub now and then whether there's a newer release (the only call the app makes besides your clusters).</summary>
    public bool CheckForUpdates { get; init; } = true;

    /// <summary>Which terminal the header's terminal button opens: "auto", "windows-terminal", "powershell", "cmd", "iterm", "custom".</summary>
    public string Terminal { get; init; } = "auto";

    /// <summary>With Terminal = "custom": the command line to run (KUBECONFIG is set for it; {kubeconfig} is replaced too).</summary>
    public string? TerminalCommand { get; init; }

    /// <summary>The namespace last used with each kubeconfig context ("" = all namespaces), restored when it's used again.</summary>
    public IReadOnlyDictionary<string, string> Namespaces { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The context last made active in the app, opened again at start-up (when it still exists). KubeKeel keeps its
    /// own choice and never writes the kubeconfig's current-context, so the user's kubectl isn't affected.
    /// </summary>
    public string? LastContext { get; init; }

    public const int MinConnectTimeoutSeconds = 2;
    public const int MaxConnectTimeoutSeconds = 120;

    /// <summary>
    /// How long to wait to reach a cluster's API server before giving up (e.g. a missing or switched-off cluster).
    /// Only the connection itself: slow requests and long-running watches on a reachable cluster aren't cut short.
    /// </summary>
    public int ConnectTimeoutSeconds { get; init; } = 10;

    /// <summary>The image for debug shells (a pod's Debug tab, a node's Shell tab): "busybox", "alpine" or "custom".</summary>
    public string DebugImage { get; init; } = "busybox";

    /// <summary>With DebugImage = "custom": the image reference (e.g. from your own registry, ideally pinned by @sha256: digest).</summary>
    public string? DebugImageCustom { get; init; }

    /// <summary>On start-up, open the page last shown (when it's on the same cluster) instead of the Overview.</summary>
    public bool OpenLastPage { get; init; }

    /// <summary>The page last shown (its path and query), kept while <see cref="OpenLastPage"/> is on.</summary>
    public string? LastPage { get; init; }

    /// <summary>Contexts KubeKeel won't change (production, say) unless changes are allowed for a while from the header.</summary>
    public IReadOnlyList<string> ProtectedContexts { get; init; } = [];

    /// <summary>
    /// Contexts from the user's own kubeconfig hidden in the app (its "Remove"): KubeKeel never edits that file, so
    /// kubectl still sees them. Shown again with "Show hidden" on the Clusters page.
    /// </summary>
    public IReadOnlyList<string> HiddenContexts { get; init; } = [];

    /// <summary>
    /// Folders whose kubeconfig files are read too (Lens's "sync folders"): read-only, like the user's own kubeconfig,
    /// and watched, so a file dropped in or changed there shows up without a refresh.
    /// </summary>
    public IReadOnlyList<string> KubeConfigFolders { get; init; } = [];

    /// <summary>
    /// Names shown in the app for contexts from the user's own kubeconfig (its "Rename"), by context name. The file
    /// keeps the real name, which kubectl and helm go on using.
    /// </summary>
    public IReadOnlyDictionary<string, string> ContextDisplayNames { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Sign-in profiles by context name (see <see cref="KubeKeel.Clusters.SignInProfiles"/>): a context with one signs in
    /// through its own cloud CLI configuration, so contexts on different cloud accounts stay signed in at once.
    /// </summary>
    public IReadOnlyDictionary<string, string> SignInProfiles { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The Prometheus to chart from, by context, as "namespace/service:port", where KubeKeel doesn't find it by itself
    /// (or finds the wrong one). Without one, it looks for the usual installs.
    /// </summary>
    public IReadOnlyDictionary<string, string> PrometheusEndpoints { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Where the Logs page follows pods, when picked there (several namespaces and/or clusters merged into one
    /// timeline). Empty: the header's context and namespace, following its changes.
    /// </summary>
    public IReadOnlyList<ClusterScope> LogScopes { get; init; } = [];

    /// <summary>
    /// Where the resource lists look, when picked on a list (one list across namespaces and/or clusters, with Cluster
    /// and Namespace columns). Shared by every list, as the header's namespace is. Empty: the header's context and
    /// namespace.
    /// </summary>
    public IReadOnlyList<ClusterScope> ListScopes { get; init; } = [];

    /// <summary>
    /// The places the Problems page shows side by side (each cluster's Overview findings). Empty: the header's context
    /// and namespace.
    /// </summary>
    public IReadOnlyList<ClusterScope> ProblemScopes { get; init; } = [];

    /// <summary>The open cluster tabs (each a context and the page it was on), restored at the next start.</summary>
    public IReadOnlyList<ClusterTab> ClusterTabs { get; init; } = [];

    /// <summary>Which of <see cref="ClusterTabs"/> is showing.</summary>
    public int ActiveClusterTab { get; init; }

    /// <summary>What's pinned to the nav (objects, lists, pages, in any cluster), oldest first.</summary>
    public IReadOnlyList<Favourite> Favourites { get; init; } = [];

    /// <summary>Insight rules (by id) the user has turned off.</summary>
    public IReadOnlyList<string> DisabledInsights { get; init; } = [];

    /// <summary>Insights shows findings in kube-system and other system namespaces (add-ons there often need privileges by design).</summary>
    public bool InsightsIncludeSystem { get; init; }

    /// <summary>When the efficiency rules (requests against use, throttling) speak up, and what they suggest.</summary>
    public EfficiencyThresholds Efficiency { get; init; } = new();

    /// <summary><see cref="Efficiency"/> as used: within range (the file may be hand-edited, or say null).</summary>
    [JsonIgnore]
    public EfficiencyThresholds EfficiencyInEffect => (Efficiency ?? new EfficiencyThresholds()).Normalized();

    /// <summary>The choices offered for <see cref="SecretHideSeconds"/> (0: never).</summary>
    public static readonly IReadOnlyList<int> SecretHideChoices = [0, 15, 30, 60, 300];

    /// <summary>
    /// A revealed secret value (the Data view, a Secret's YAML) is hidden again after this many seconds; and a copied
    /// one cleared from the clipboard (with <see cref="ClearCopiedSecrets"/>). 0: never.
    /// </summary>
    public int SecretHideSeconds { get; init; } = 60;

    /// <summary>Revealed secret values are hidden as soon as the KubeKeel window loses focus (screen sharing, switching app).</summary>
    public bool HideSecretsOnBlur { get; init; } = true;

    /// <summary>A copied secret value is cleared from the clipboard after <see cref="SecretHideSeconds"/>, if it's still there.</summary>
    public bool ClearCopiedSecrets { get; init; } = true;

    /// <summary><see cref="SecretHideSeconds"/> as a time; null for never (and for nonsense in a hand-edited file).</summary>
    public TimeSpan? SecretHideAfter => SecretHideSeconds > 0 ? TimeSpan.FromSeconds(Math.Min(SecretHideSeconds, 3600)) : null;

    /// <summary><see cref="ConnectTimeoutSeconds"/>, kept within the allowed range (the file may be hand-edited).</summary>
    [JsonIgnore]
    public TimeSpan ConnectTimeout => TimeSpan.FromSeconds(Math.Clamp(ConnectTimeoutSeconds, MinConnectTimeoutSeconds, MaxConnectTimeoutSeconds));

    // records compare dictionaries by reference; compare the namespaces by content so "no change" is detected
    public bool Equals(AppSettings? other) =>
        other is not null &&
        Theme == other.Theme &&
        DrawerOnTypeChange == other.DrawerOnTypeChange &&
        RevealInNavigation == other.RevealInNavigation &&
        ShowHeaderLabels == other.ShowHeaderLabels &&
        CheckForUpdates == other.CheckForUpdates &&
        Terminal == other.Terminal &&
        TerminalCommand == other.TerminalCommand &&
        LastContext == other.LastContext &&
        ConnectTimeoutSeconds == other.ConnectTimeoutSeconds &&
        DebugImage == other.DebugImage &&
        DebugImageCustom == other.DebugImageCustom &&
        InsightsIncludeSystem == other.InsightsIncludeSystem &&
        Equals(Efficiency, other.Efficiency) &&
        SecretHideSeconds == other.SecretHideSeconds &&
        HideSecretsOnBlur == other.HideSecretsOnBlur &&
        ClearCopiedSecrets == other.ClearCopiedSecrets &&
        DisabledInsights.SequenceEqual(other.DisabledInsights) &&
        ProtectedContexts.SequenceEqual(other.ProtectedContexts) &&
        HiddenContexts.SequenceEqual(other.HiddenContexts) &&
        KubeConfigFolders.SequenceEqual(other.KubeConfigFolders) &&
        LogScopes.SequenceEqual(other.LogScopes) &&
        ListScopes.SequenceEqual(other.ListScopes) &&
        ProblemScopes.SequenceEqual(other.ProblemScopes) &&
        ClusterTabs.SequenceEqual(other.ClusterTabs) &&
        ActiveClusterTab == other.ActiveClusterTab &&
        Favourites.SequenceEqual(other.Favourites) &&
        ContextDisplayNames.Count == other.ContextDisplayNames.Count &&
        ContextDisplayNames.All(p => other.ContextDisplayNames.TryGetValue(p.Key, out var name) && name == p.Value) &&
        SignInProfiles.Count == other.SignInProfiles.Count &&
        SignInProfiles.All(p => other.SignInProfiles.TryGetValue(p.Key, out var profile) && profile == p.Value) &&
        PrometheusEndpoints.Count == other.PrometheusEndpoints.Count &&
        PrometheusEndpoints.All(p => other.PrometheusEndpoints.TryGetValue(p.Key, out var endpoint) && endpoint == p.Value) &&
        OpenLastPage == other.OpenLastPage &&
        LastPage == other.LastPage &&
        Namespaces.Count == other.Namespaces.Count &&
        Namespaces.All(p => other.Namespaces.TryGetValue(p.Key, out var value) && value == p.Value);

    public override int GetHashCode() => HashCode.Combine(Theme, DrawerOnTypeChange, RevealInNavigation, ShowHeaderLabels, CheckForUpdates, Terminal, Namespaces.Count);
}

public interface ISettingsService
{
    AppSettings Current { get; }

    /// <summary>Raised after <see cref="Update"/> changes the settings.</summary>
    event EventHandler? Changed;

    /// <summary>Applies a change (e.g. <c>s =&gt; s with { Theme = ThemeMode.Dark }</c>) and saves it.</summary>
    void Update(Func<AppSettings, AppSettings> change);
}

/// <summary>
/// Settings kept in a JSON file (enums as names, so the file is readable and survives reordering). With no
/// file path the settings live in memory only. A missing or corrupt file gives the defaults.
/// </summary>
public sealed class SettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string? _filePath;
    private readonly Lock _lock = new();

    public SettingsService(string? filePath = null)
    {
        _filePath = filePath;
        Current = Load(filePath);
    }

    public AppSettings Current { get; private set; }

    public event EventHandler? Changed;

    public void Update(Func<AppSettings, AppSettings> change)
    {
        lock (_lock)
        {
            var updated = change(Current);
            if (updated == Current)
            {
                return;
            }

            Current = updated;
            Save();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static AppSettings Load(string? filePath)
    {
        try
        {
            if (filePath is not null && File.Exists(filePath))
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(filePath), Json) ?? new AppSettings();
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // fall back to defaults; the next change rewrites the file
        }

        return new AppSettings();
    }

    private void Save()
    {
        if (_filePath is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            File.WriteAllText(_filePath, JsonSerializer.Serialize(Current, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // keep working with the in-memory settings
        }
    }
}
