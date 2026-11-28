using KubePilot.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Photino.Blazor;

namespace KubePilot.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // settings and window position from the app's previous name (~/.kubepilot) carry over
        AppIdentity.MoveDataFolderFromPreviousName();

        // Serve _content/* from the static web assets manifest when running from a build output
        var fileProvider = StaticWebAssetsFileProvider.Create(Path.Combine(AppContext.BaseDirectory, "wwwroot"));
        var builder = PhotinoBlazorAppBuilder.CreateDefault(fileProvider, args);

        builder.Services.AddLogging(logging =>
        {
#if DEBUG
            logging.AddDebug();
            logging.SetMinimumLevel(LogLevel.Debug);
#endif
        });
        builder.Services.AddKubePilotUI();
        builder.Services.AddSingleton<KubePilot.Services.IExternalBrowser, ExternalBrowser>();
        builder.Services.AddSingleton<KubePilot.Services.ITerminalLauncher, ExternalTerminal>();
        builder.Services.AddSingleton<KubePilot.Settings.ISettingsService>(_ => new KubePilot.Settings.SettingsService(AppIdentity.DataFile("settings.json")));

        builder.RootComponents.Add<Routes>("#app");

        var app = builder.Build();

        // load the active cluster's nav and namespaces while the window opens and Blazor boots behind the splash
        app.Services.GetRequiredService<KubePilot.Services.StartupPreloader>().Start();

        var settings = WindowSettings.Load();
        var window = app.MainWindow
            .SetTitle(AppIdentity.DisplayName)
            .SetUseOsDefaultSize(false)
            .SetUseOsDefaultLocation(settings.Left is null)
            .SetSize(settings.Width, settings.Height);

        var icon = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "appicon.ico" : "appicon.png");
        if (File.Exists(icon))
        {
            window.SetIconFile(icon);
        }

        if (settings.Left is not null && settings.Top is not null)
        {
            window.SetLeft(settings.Left.Value).SetTop(settings.Top.Value);
        }

        if (settings.Maximized)
        {
            window.SetMaximized(true);
        }

        window.RegisterWindowClosingHandler((_, _) =>
        {
            WindowSettings.Save(window);
            return false; // allow the window to close
        });

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            window.ShowMessage($"{AppIdentity.DisplayName} - unexpected error", e.ExceptionObject.ToString());
        };

        app.Run();
    }
}
