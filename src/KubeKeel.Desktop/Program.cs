using KubeKeel.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Photino.Blazor;

namespace KubeKeel.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // settings and window position from the app's previous name (~/.KubeKeel) carry over
        AppIdentity.MoveDataFolderFromPreviousName();

        // the app's own log (Settings → Copy diagnostics shows the recent part)
        var log = KubeKeel.Logging.AppLog.Configure(AppIdentity.DataFile("logs"));
        AppIdentity.IsStoreInstall = OperatingSystem.IsWindows() && StorePackage.IsPackaged();
        log.Info("App", $"{AppIdentity.DisplayName} {AppIdentity.Version}{(AppIdentity.IsLocalBuild ? " (local build)" : "")} starting on {System.Runtime.InteropServices.RuntimeInformation.OSDescription}{(AppIdentity.IsStoreInstall ? " (Store package)" : "")}");
        TaskScheduler.UnobservedTaskException += (_, e) => log.Warn("App", "A background task failed unobserved", e.Exception);

        // Serve _content/* from the static web assets manifest when running from a build output
        var fileProvider = StaticWebAssetsFileProvider.Create(WebRoot());
        var builder = PhotinoBlazorAppBuilder.CreateDefault(fileProvider, args);

        builder.Services.AddLogging(logging =>
        {
#if DEBUG
            logging.AddDebug();
            logging.SetMinimumLevel(LogLevel.Debug);
#endif
        });
        builder.Services.AddKubeKeelUI();
        builder.Services.AddSingleton<KubeKeel.Services.IExternalBrowser, ExternalBrowser>();
        builder.Services.AddSingleton<KubeKeel.Services.ITerminalLauncher, ExternalTerminal>();
        builder.Services.AddSingleton<KubeKeel.Services.IFileSaver, FileSaver>();
        builder.Services.AddSingleton<KubeKeel.Services.IFolderPicker, FolderPicker>();
        builder.Services.AddSingleton<KubeKeel.Settings.ISettingsService>(_ => new KubeKeel.Settings.SettingsService(AppIdentity.DataFile("settings.json")));

        builder.RootComponents.Add<Routes>("#app");

        var app = builder.Build();

        // load the active cluster's nav and namespaces while the window opens and Blazor boots behind the splash
        app.Services.GetRequiredService<KubeKeel.Services.StartupPreloader>().Start();

        // contexts added or changed in kubeconfig files (az aks get-credentials, kind, a watched folder) appear by themselves
        app.Services.GetRequiredService<KubeKeel.Services.KubeConfigWatchService>().Start();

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

        // the saved position can be on a monitor that's gone (closed last on a second screen, now on one): bring the
        // window back where it can be seen
        if (settings.Left is not null)
        {
            window.RegisterWindowCreatedHandler((_, _) => WindowSettings.BringOnScreen(window, settings));
        }

        window.RegisterWindowClosingHandler((_, _) =>
        {
            WindowSettings.Save(window);
            return false; // allow the window to close
        });

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            log.Error("App", "Unhandled exception", e.ExceptionObject as Exception);
            window.ShowMessage($"{AppIdentity.DisplayName} - unexpected error", e.ExceptionObject.ToString());
        };

        app.Run();
    }

    // Next to the executable, except in a macOS app bundle: there the web assets live in Contents/Resources, since
    // codesign rejects anything but code in Contents/MacOS (it reads folders like _content/KubeKeel.UI as bundles)
    private static string WebRoot()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var bundled = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "wwwroot"));
        return !Directory.Exists(beside) && Directory.Exists(bundled) ? bundled : beside;
    }
}
