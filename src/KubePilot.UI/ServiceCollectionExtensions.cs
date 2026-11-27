using KubePilot.Clusters;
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

        return services;
    }
}
