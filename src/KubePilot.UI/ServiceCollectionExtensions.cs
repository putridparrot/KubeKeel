using KubePilot.Clusters;
using KubePilot.Resources;
using KubePilot.Services;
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

        return services;
    }
}
