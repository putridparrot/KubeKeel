using Bunit;
using KubeKeel.Changes;
using KubeKeel.Clusters;
using KubeKeel.Services;
using KubeKeel.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;

namespace KubeKeel.UI.Tests;

/// <summary>A bUnit context with what the app's components expect: Fluent UI, settings in memory, the status bar.</summary>
public abstract class UiTest : BunitContext
{
    protected UiTest()
    {
        JSInterop.Mode = JSRuntimeMode.Loose; // Fluent UI and Monaco call into JS: answer with defaults
        Services.AddFluentUIComponents();
        Services.AddSingleton<ISettingsService>(Settings);
        Services.AddSingleton<StatusBarState>();
        Services.AddSingleton(Guard);
        Services.AddSingleton(Log);
        Services.AddSingleton<ApplyYamlDraft>();
        Services.AddSingleton<InsightRulesService>();
        Services.AddSingleton<IKubernetesClientService>(new FakeClientService());
        Services.AddScoped<HistoryService>(); // page headings' back/forward
        Services.AddSingleton<IExternalBrowser, NoBrowser>();
        Services.AddSingleton<IClipboardService, NoClipboard>();
        Services.AddSingleton(new KubeKeel.Security.ImageScanner()); // nothing scanned: no image findings unless a test scans

        // resolved only when a component asks (it needs the IClusterManager from UseCluster); nothing here writes files
        var scratch = Path.Combine(Path.GetTempPath(), "KubeKeel-ui-tests");
        Services.AddSingleton(sp => new ClusterCatalog(sp.GetRequiredService<IClusterManager>(),
            new KubeConfigEditor(Path.Combine(scratch, "kubeconfigs"), Path.Combine(scratch, "backups")), Settings));
    }

    protected SettingsService Settings { get; } = new();

    protected ChangeLog Log { get; } = new(null);

    protected ChangeGuard Guard => _guard ??= new ChangeGuard(() => Settings.Current.ProtectedContexts);
    private ChangeGuard? _guard;

    /// <summary>The API every connection uses (through the guard and change log, as in the app).</summary>
    protected RecordingApi Api { get; } = new();

    protected void UseCluster(string context = "test") =>
        Services.AddSingleton<IClusterManager>(new FakeClusterManager(new KubeKeel.Api.GuardedKubeApi(context, Api, Guard, Log), context));
}

internal sealed class NoBrowser : IExternalBrowser
{
    public void Open(string url) { }
    public void OpenFolder(string path) { }
}

internal sealed class NoClipboard : IClipboardService
{
    public string? Last { get; private set; }

    public Task ToClipboardAsync(string value)
    {
        Last = value;
        return Task.CompletedTask;
    }
}