using Microsoft.Extensions.Logging;
using KubeKeel.Clusters;
using KubeKeel.Resources;
using KubeKeel.Services;
using KubeKeel.Settings;
using KubeKeel.Streaming;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components.Components.Tooltip;

namespace KubeKeel;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers everything the KubeKeel UI needs, independent of the host (Photino today, a web host later).
    /// </summary>
    public static IServiceCollection AddKubeKeelUI(this IServiceCollection services)
    {
        services.AddFluentUIComponents();

        // warnings and errors (Blazor's included) to ~/.kubekeel/logs
        services.AddLogging(logging => logging.AddProvider(new AppLogProvider()));

        services.AddScoped<IClipboardService, ClipboardService>();
        services.AddScoped<SecretVisibility>(); // revealed secrets hide again; copied ones leave the clipboard (Settings → Privacy)
        services.AddScoped<ITooltipService, TooltipService>();
        // one kubeconfig + connection pool for the whole app; the typed service tracks the "active" context
        // every change to a cluster goes through GuardedKubeApi: refused for protected contexts (until unlocked) and
        // recorded in the change log (~/.kubekeel/changes.jsonl)
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<ISettingsService>();
            return new KubeKeel.Clusters.ChangeGuard(() => settings.Current.ProtectedContexts);
        });
        services.AddSingleton(_ => new KubeKeel.Changes.ChangeLog(AppIdentity.DataFile("changes.jsonl")));
        services.AddSingleton<IClusterManager>(sp =>
        {
            var settings = sp.GetRequiredService<ISettingsService>();
            var guard = sp.GetRequiredService<KubeKeel.Clusters.ChangeGuard>();
            var log = sp.GetRequiredService<KubeKeel.Changes.ChangeLog>();
            return new ClusterManager(connectTimeout: () => settings.Current.ConnectTimeout,
                wrapApi: (context, api) => new KubeKeel.Api.GuardedKubeApi(context, api, guard, log),
                kubeConfigFolder: AppIdentity.KubeConfigFolder,
                signInProfile: context => settings.Current.SignInProfiles.GetValueOrDefault(context),
                signInFolder: AppIdentity.DataFile("sign-in"),
                watchedFolders: () => settings.Current.KubeConfigFolders);
        });

        // reloads when kubeconfig files change (the host starts it)
        services.AddSingleton<KubeConfigWatchService>();

        // CPU and memory over time from the cluster's Prometheus (found by itself, or set per context)
        services.AddSingleton(sp =>
        {
            var clusters = sp.GetRequiredService<IClusterManager>();
            var settings = sp.GetRequiredService<ISettingsService>();
            var metrics = new KubeKeel.Metrics.PrometheusMetrics(context => clusters.GetConnection(context).Api,
                context => settings.Current.PrometheusEndpoints.GetValueOrDefault(context));
            clusters.ContextsChanged += (_, _) =>
            {
                foreach (var context in clusters.Contexts)
                {
                    metrics.Forget(context.Name); // a changed cluster may have a different Prometheus
                }
            };
            return metrics;
        });

        // image vulnerability scans with Trivy (on request; remembered for a day per image)
        services.AddSingleton(_ => new KubeKeel.Security.ImageScanner());

        // a cloud account's clusters (az, aws, gcloud), for Add cluster
        services.AddSingleton(_ => new CloudClusters(AppIdentity.DataFile("sign-in"), AppIdentity.DataFile("tmp")));
        services.AddScoped<IKubernetesClientService, KubernetesClientService>();

        // adding, renaming and hiding clusters; only KubeKeel's own kubeconfig folder is ever written
        services.AddSingleton(_ => new KubeConfigEditor(AppIdentity.KubeConfigFolder, AppIdentity.DataFile("kubeconfig-backups")));
        services.AddSingleton(sp => new ClusterCatalog(sp.GetRequiredService<IClusterManager>(),
            sp.GetRequiredService<KubeConfigEditor>(), sp.GetRequiredService<ISettingsService>()));

        // generic, live resource views: discovery per context, and watchers shared between views
        services.AddSingleton<IApiDiscovery>(sp => new ApiDiscovery(sp.GetRequiredService<IClusterManager>()));
        services.AddSingleton<IResourceWatcherPool>(sp => new ResourceWatcherPool(sp.GetRequiredService<IClusterManager>()));
        services.AddSingleton<IResourceColumnResolver>(sp => new ResourceColumnResolver(sp.GetRequiredService<IClusterManager>()));

        // port-forwards outlive the page that started them, so one manager for the app
        services.AddSingleton(sp =>
        {
            var clusters = sp.GetRequiredService<IClusterManager>();
            return new PortForwardManager(context => clusters.GetConnection(context).PodStreams());
        });
        // the host registers IExternalBrowser (opening a browser is platform-specific)

        // in-memory settings unless the host registers a persisted ISettingsService (it wins: registered later)
        services.TryAddSingleton<ISettingsService>(_ => new SettingsService());
        services.AddSingleton<ThemeState>();

        // helm, for changing releases (rollback, uninstall); it sees the same kubeconfig files as the app
        services.AddSingleton(sp => new KubeKeel.Helm.HelmCli(() => sp.GetRequiredService<IClusterManager>().KubeConfigPaths,
            environmentFor: context => sp.GetRequiredService<IClusterManager>().SignInEnvironment(context)));

        // chart repositories, searching them, installing and upgrading (helm repo/search/show/install/upgrade)
        services.AddSingleton(sp => new KubeKeel.Helm.HelmCharts(sp.GetRequiredService<KubeKeel.Helm.HelmCli>(), AppIdentity.DataFile("tmp")));

        // loads the first screen's data while the splash shows; the host calls Start() as early as it can
        services.AddSingleton<StartupPreloader>();

        // the status bar: the active cluster's health, what the page reports, recent action results
        services.AddSingleton<StatusBarState>();
        services.AddSingleton<UpdateService>();
        services.AddScoped<HistoryService>(); // back/forward: per window, like NavigationManager
        services.AddScoped<ClusterTabsState>(); // cluster tabs: per window, like the current context
        services.AddScoped<FavouritesState>();  // pinned objects, lists and pages (opening one may switch cluster)
        services.AddScoped<AppCommands>();    // the command palette's requests to the layout and header
        services.AddSingleton<KubeKeel.Actions.PermissionChecker>(); // kubectl auth can-i, cached per context
        services.AddSingleton<InsightRulesService>();                // shared by the Insights page and the drawer
        services.AddScoped<ApplyYamlDraft>();                        // YAML handed to Apply YAML to review (an Insights fix)
        services.AddSingleton(sp =>
        {
            var clusters = sp.GetRequiredService<IClusterManager>();
            return new ClusterHealthMonitor(context => clusters.GetConnection(context).Api);
        });

        return services;
    }
}
