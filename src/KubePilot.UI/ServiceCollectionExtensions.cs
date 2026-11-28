using KubePilot.Clusters;
using KubePilot.Resources;
using KubePilot.Services;
using KubePilot.Settings;
using KubePilot.Streaming;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using Microsoft.FluentUI.AspNetCore.Components.Components.Tooltip;

namespace KubePilot;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers everything the KubePilot UI needs, independent of the host (Photino today, a web host later).
    /// </summary>
    public static IServiceCollection AddKubePilotUI(this IServiceCollection services)
    {
        services.AddFluentUIComponents();

        services.AddScoped<IClipboardService, ClipboardService>();
        services.AddScoped<ITooltipService, TooltipService>();
        // one kubeconfig + connection pool for the whole app; the typed service tracks the "active" context
        services.AddSingleton<IClusterManager>(_ => new ClusterManager());
        services.AddScoped<IKubernetesClientService, KubernetesClientService>();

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
        services.AddSingleton(sp => new KubePilot.Helm.HelmCli(sp.GetRequiredService<IClusterManager>().KubeConfigPaths));

        // loads the first screen's data while the splash shows; the host calls Start() as early as it can
        services.AddSingleton<StartupPreloader>();

        // the status bar: the active cluster's health, what the page reports, recent action results
        services.AddSingleton<StatusBarState>();
        services.AddSingleton<UpdateService>();
        services.AddScoped<HistoryService>(); // back/forward: per window, like NavigationManager
        services.AddSingleton<KubePilot.Actions.PermissionChecker>(); // kubectl auth can-i, cached per context
        services.AddSingleton(sp =>
        {
            var clusters = sp.GetRequiredService<IClusterManager>();
            return new ClusterHealthMonitor(context => clusters.GetConnection(context).Api);
        });

        return services;
    }
}
