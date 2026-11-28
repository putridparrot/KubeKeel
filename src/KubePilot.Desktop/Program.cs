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

        builder.RootComponents.Add<Routes>("#app");

        var app = builder.Build();

        var settings = WindowSettings.Load();
        var window = app.MainWindow
            .SetTitle("KubePilot")
            .SetUseOsDefaultSize(false)
            .SetUseOsDefaultLocation(settings.Left is null)
            .SetSize(settings.Width, settings.Height);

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
            window.ShowMessage("KubePilot - unexpected error", e.ExceptionObject.ToString());
        };

        app.Run();
    }
}
