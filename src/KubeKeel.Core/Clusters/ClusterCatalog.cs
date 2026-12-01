using k8s;
using KubeKeel.Settings;

namespace KubeKeel.Clusters;

/// <summary>What a rename or remove did, and how to take it back.</summary>
/// <param name="Message">Said to the user ("Removed dev", "Hid prod: kubectl still has it").</param>
/// <param name="Undo">Puts things back as they were.</param>
public sealed record ClusterChange(string Message, Action Undo);

/// <summary>
/// The clusters as the app shows them: the kubeconfig's contexts, less the hidden ones, under their display names.
/// <para>
/// Changes never touch the user's own kubeconfig. A context from it is <em>hidden</em> rather than removed, and
/// given a <em>display name</em> rather than renamed (both kept in settings), so kubectl and helm see no change.
/// Only clusters added in the app, which live in KubeKeel's own folder, are really renamed or removed.
/// </para>
/// </summary>
public sealed class ClusterCatalog(IClusterManager clusters, KubeConfigEditor editor, ISettingsService settings)
{
    public KubeConfigEditor Editor => editor;

    /// <summary>True when the context was added in the app (so it can really be renamed and removed).</summary>
    public bool IsAddedInApp(KubeContext context) => clusters.IsInKubeConfigFolder(context);

    public bool IsHidden(string context) => settings.Current.HiddenContexts.Contains(context);

    /// <summary>The name to show: the display name set in the app, else the context's own name.</summary>
    public string DisplayName(string context) =>
        settings.Current.ContextDisplayNames.TryGetValue(context, out var name) && !string.IsNullOrWhiteSpace(name) ? name : context;

    public IReadOnlyList<KubeContext> Visible => clusters.Contexts.Where(c => !IsHidden(c.Name)).ToList();

    // ---------- adding ----------

    /// <summary>Checks a kubeconfig before adding it (contexts, problems, names already in use).</summary>
    public KubeConfigPreview Preview(string yaml) => KubeConfigEditor.Parse(yaml, clusters.Contexts.Select(c => c.Name));

    /// <summary>
    /// Adds a kubeconfig as a new file in KubeKeel's folder and reloads. Returns the contexts added (under their
    /// final names).
    /// </summary>
    public IReadOnlyList<string> Add(string yaml, IReadOnlyDictionary<string, string>? renames = null, string? sourceDirectory = null)
    {
        var configuration = clusters.LastLoad.Configuration;
        var file = editor.Add(yaml, renames,
            (configuration.Clusters ?? []).Select(c => c.Name).OfType<string>(),
            (configuration.Users ?? []).Select(u => u.Name).OfType<string>(),
            sourceDirectory);
        clusters.Reload();

        return clusters.Contexts.Where(c => SameFile(c.SourceFile, file)).Select(c => c.Name).ToList();
    }

    /// <summary>
    /// Connects to one context of a kubeconfig that hasn't been added yet and asks for the server's version (a request
    /// any signed-in user may make). Returns the version; throws with the reason when it can't connect.
    /// </summary>
    /// <param name="signIn">A sign-in profile's variables for the credential plugin (a cloud account's clusters), if any.</param>
    public static async Task<string> TestConnectionAsync(string yaml, string context, TimeSpan timeout, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? signIn = null)
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(yaml));
        var config = await KubernetesClientConfiguration.LoadKubeConfigAsync(stream);
        var user = config.Contexts?.FirstOrDefault(c => c.Name == context)?.ContextDetails?.User;
        if (signIn is { Count: > 0 } && user is not null && CredentialPlugins.For(config, user) is not null)
        {
            config = SignInProfiles.WithEnvironment(config, user, signIn);
        }

        var configuration = await Task.Run(() => KubernetesClientConfiguration.BuildConfigFromConfigObject(config, context), cancellationToken);
        using var client = new Kubernetes(configuration);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            var version = await client.Version.GetCodeAsync(limit.Token);
            return version.GitVersion;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"No answer from {configuration.Host} within {timeout.TotalSeconds:0}s.");
        }
    }

    // ---------- renaming ----------

    public ClusterChange Rename(KubeContext context, string newName)
    {
        newName = newName.Trim();
        var before = settings.Current;

        if (!IsAddedInApp(context))
        {
            // the user's own kubeconfig: a name for the app only
            var names = new Dictionary<string, string>(before.ContextDisplayNames, StringComparer.Ordinal);
            if (newName.Length == 0 || newName == context.Name)
            {
                names.Remove(context.Name);
            }
            else
            {
                names[context.Name] = newName;
            }

            settings.Update(s => s with { ContextDisplayNames = names });
            return new ClusterChange(
                newName.Length == 0 || newName == context.Name
                    ? $"{context.Name} shows under its own name again"
                    : $"{context.Name} shows as {newName} in KubeKeel (kubectl still calls it {context.Name})",
                () => settings.Update(s => s with { ContextDisplayNames = before.ContextDisplayNames }));
        }

        if (newName.Length == 0 || newName == context.Name)
        {
            return new ClusterChange("Nothing to change", () => { });
        }

        if (clusters.Contexts.Any(c => c.Name == newName))
        {
            throw new InvalidOperationException($"There's already a context called {newName}.");
        }

        var file = context.SourceFile!;
        var backup = editor.Rename(file, context.Name, newName);
        settings.Update(s => Moved(s, context.Name, newName));
        clusters.Reload();

        return new ClusterChange($"Renamed {context.Name} to {newName}", () =>
        {
            editor.Restore(backup, file);
            settings.Update(s => Moved(s, newName, context.Name));
            clusters.Reload();
        });
    }

    // ---------- removing ----------

    public ClusterChange Remove(KubeContext context)
    {
        var before = settings.Current;

        if (!IsAddedInApp(context))
        {
            settings.Update(s => s with { HiddenContexts = [.. s.HiddenContexts.Where(c => c != context.Name), context.Name] });
            return new ClusterChange($"Hid {context.Name} (it's still in your kubeconfig, for kubectl)",
                () => Unhide(context.Name));
        }

        var file = context.SourceFile!;
        var backup = editor.Remove(file, context.Name);
        settings.Update(s => Forgotten(s, context.Name));
        clusters.Reload();

        return new ClusterChange($"Removed {context.Name}", () =>
        {
            editor.Restore(backup, file);
            settings.Update(s => s with
            {
                ProtectedContexts = before.ProtectedContexts,
                Namespaces = before.Namespaces,
                ContextDisplayNames = before.ContextDisplayNames,
                SignInProfiles = before.SignInProfiles,
                PrometheusEndpoints = before.PrometheusEndpoints,
                HiddenContexts = before.HiddenContexts,
                LogScopes = before.LogScopes,
                ListScopes = before.ListScopes,
                ProblemScopes = before.ProblemScopes,
                ClusterTabs = before.ClusterTabs,
                ActiveClusterTab = before.ActiveClusterTab,
                Favourites = before.Favourites
            });
            clusters.Reload();
        });
    }

    public void Unhide(string context) =>
        settings.Update(s => s with { HiddenContexts = s.HiddenContexts.Where(c => c != context).ToList() });

    // ---------- settings that name a context ----------

    // a renamed context keeps what was remembered for it: protected, its namespace, being the last one used
    public static AppSettings Moved(AppSettings s, string from, string to) => s with
    {
        ProtectedContexts = s.ProtectedContexts.Select(c => c == from ? to : c).Distinct().Order(StringComparer.Ordinal).ToList(),
        Namespaces = Rekey(s.Namespaces, from, to),
        ContextDisplayNames = Rekey(s.ContextDisplayNames, from, to),
        SignInProfiles = Rekey(s.SignInProfiles, from, to),
        PrometheusEndpoints = Rekey(s.PrometheusEndpoints, from, to),
        HiddenContexts = s.HiddenContexts.Select(c => c == from ? to : c).Distinct().ToList(),
        LogScopes = Rename(s.LogScopes, from, to),
        ListScopes = Rename(s.ListScopes, from, to),
        ProblemScopes = Rename(s.ProblemScopes, from, to),
        ClusterTabs = s.ClusterTabs.Select(t => t.Context == from ? t with { Context = to } : t).ToList(),
        Favourites = s.Favourites.Select(f => f.Context == from ? f with { Context = to } : f).ToList(),
        LastContext = s.LastContext == from ? to : s.LastContext
    };

    public static AppSettings Forgotten(AppSettings s, string context) => s with
    {
        ProtectedContexts = s.ProtectedContexts.Where(c => c != context).ToList(),
        Namespaces = s.Namespaces.Where(p => p.Key != context).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
        ContextDisplayNames = s.ContextDisplayNames.Where(p => p.Key != context).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
        SignInProfiles = s.SignInProfiles.Where(p => p.Key != context).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
        PrometheusEndpoints = s.PrometheusEndpoints.Where(p => p.Key != context).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
        HiddenContexts = s.HiddenContexts.Where(c => c != context).ToList(),
        LogScopes = s.LogScopes.Where(l => l.Context != context).ToList(),
        ListScopes = s.ListScopes.Where(l => l.Context != context).ToList(),
        ProblemScopes = s.ProblemScopes.Where(l => l.Context != context).ToList(),
        ClusterTabs = s.ClusterTabs.Where(t => t.Context != context).ToList(),
        Favourites = s.Favourites.Where(f => f.Context != context).ToList(),
        LastContext = s.LastContext == context ? null : s.LastContext
    };

    private static IReadOnlyList<ClusterScope> Rename(IEnumerable<ClusterScope> scopes, string from, string to) =>
        ClusterScope.Normalise(scopes.Select(s => s.Context == from ? s with { Context = to } : s));

    private static Dictionary<string, string> Rekey(IReadOnlyDictionary<string, string> map, string from, string to)
    {
        var result = map.Where(p => p.Key != from).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        if (map.TryGetValue(from, out var value))
        {
            result[to] = value;
        }

        return result;
    }

    private static bool SameFile(string? a, string b) =>
        a is not null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}
