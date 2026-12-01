using System.Diagnostics;
using KubeKeel;
using KubeKeel.Components;
using KubeKeel.Screenshots;
using KubeKeel.Services;
using KubeKeel.Settings;

// Hosts the app's UI (the same components the desktop app shows) as a local Blazor Server site, then opens pages in
// headless Edge/Chrome and saves screenshots. Usage (see run.ps1):
//   dotnet run -- --kubeconfig <file> --out <folder> [--theme light|dark] [--only overview,pods] [--browser <exe>]
var options = ScreenshotOptions.Parse(args);

// before anything reads it: the demo kubeconfig only, so no other cluster or context appears in the pictures
Environment.SetEnvironmentVariable("KUBECONFIG", options.Kubeconfig);

var work = Path.Combine(Path.GetTempPath(), "kubekeel-screenshots");
Directory.CreateDirectory(work);
var settingsFile = Path.Combine(work, "settings.json");
File.Delete(settingsFile);
var settings = new SettingsService(settingsFile);
settings.Update(s => s with { Theme = options.Theme, ShowHeaderLabels = true, CheckForUpdates = false, RevealInNavigation = true });

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Development" });
builder.WebHost.UseStaticWebAssets();
builder.WebHost.UseUrls($"http://127.0.0.1:{options.Port}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddKubeKeelUI();
builder.Services.AddSingleton<ISettingsService>(settings);
builder.Services.AddSingleton<IExternalBrowser, NoBrowser>();
builder.Services.AddSingleton<ITerminalLauncher, NoTerminal>();

// the change log in the pictures: made-up changes to the demo, in memory (never your own ~/.kubekeel/changes.jsonl)
builder.Services.AddSingleton(_ => DemoChanges.Log(new KubeKeel.Clusters.ClusterManager().CurrentContextName ?? "docker-desktop"));

var app = builder.Build();
app.UseStaticFiles();
app.UseAntiforgery();
app.MapStaticAssets(); // the fingerprinted names the style bundle @imports (…bundle.scp.css) are only served from here
app.MapRazorComponents<App>().AddInteractiveServerRenderMode().AddAdditionalAssemblies(typeof(Routes).Assembly);
_ = app.Services.GetRequiredService<StartupPreloader>().Start(); // runs in the background, like the desktop app
await app.StartAsync();

var debugPort = options.Port + 1;
var browser = Process.Start(new ProcessStartInfo(options.Browser)
{
    ArgumentList =
    {
        "--headless=new", $"--remote-debugging-port={debugPort}", $"--user-data-dir={Path.Combine(work, "browser")}",
        "--no-first-run", "--hide-scrollbars", $"--window-size={Viewport.Width},{Viewport.Height}", "about:blank"
    },
    UseShellExecute = false
})!;

var failures = 0;
try
{
    await using var cdp = await Cdp.ConnectAsync(debugPort, TimeSpan.FromSeconds(30));
    var page = new Page(cdp, $"http://127.0.0.1:{options.Port}");

    Directory.CreateDirectory(options.Out);
    foreach (var shot in Shots.All.Where(s => options.Only.Count == 0 || options.Only.Contains(s.Name)))
    {
        try
        {
            Console.Write($"{shot.Name,-20}");
            var size = shot.Output;
            await cdp.SendAsync("Emulation.setDeviceMetricsOverride", new { width = size.Width, height = size.Height, deviceScaleFactor = size.Scale, mobile = false });
            await page.OpenAsync(shot.Path);
            await shot.Setup(page);
            await Task.Delay(shot.Settle);
            if (options.Eval is { } js)
            {
                Console.Write($" eval: {await cdp.EvalAsync(js)}");
            }

            var file = Path.Combine(options.Out, $"{shot.Name}.{size.Format}");
            await page.SaveAsync(file, size);
            Console.WriteLine($" {new FileInfo(file).Length / 1024} KB");
        }
        catch (Exception e)
        {
            failures++;
            Console.WriteLine($" FAILED: {e.Message}");
        }
    }
}
finally
{
    try { browser.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
    await app.StopAsync();
}

return failures == 0 ? 0 : 1;

internal sealed record ScreenshotOptions(string Kubeconfig, string Out, ThemeMode Theme, IReadOnlySet<string> Only, string Browser, int Port, string? Eval)
{
    public static ScreenshotOptions Parse(string[] args)
    {
        string? Value(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();

        var browser = Value("--browser") ?? new[]
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
            "/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/microsoft-edge"
        }.FirstOrDefault(File.Exists) ?? throw new InvalidOperationException("No Edge or Chrome found: pass --browser <path>.");

        return new ScreenshotOptions(
            Path.GetFullPath(Value("--kubeconfig") ?? throw new ArgumentException("--kubeconfig <file> is required")),
            Path.GetFullPath(Value("--out") ?? "screens"),
            Value("--theme") == "dark" ? ThemeMode.Dark : ThemeMode.Light, // light by default: it stands out on the dark website
            (Value("--only") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(),
            browser,
            int.TryParse(Value("--port"), out var port) ? port : 5199,
            Value("--eval")); // debugging: JavaScript to run on each page before its picture, result printed
    }
}

internal static class DemoChanges
{
    public static KubeKeel.Changes.ChangeLog Log(string context)
    {
        var log = new KubeKeel.Changes.ChangeLog(null);
        const string ns = "kubekeel-demo";
        log.Record(context, "helm rollback", $"{ns}/status-page to revision 1", null, $"helm rollback status-page 1 -n {ns} --kube-context {context}", null, null);
        log.Record(context, "create", $"/apis/policy/v1/namespaces/{ns}/poddisruptionbudgets", "application/json",
            """{"apiVersion":"policy/v1","kind":"PodDisruptionBudget","metadata":{"name":"catalog-api","namespace":"kubekeel-demo"},"spec":{"maxUnavailable":1,"selector":{"matchLabels":{"app":"catalog-api"}}}}""",
            null, null);
        var scale = log.Record(context, "patch", $"/apis/apps/v1/namespaces/{ns}/deployments/storefront", "application/strategic-merge-patch+json",
            """{"spec":{"replicas":3}}""",
            """{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"storefront","namespace":"kubekeel-demo"},"spec":{"replicas":2}}""",
            """{"spec":{"replicas":2}}""");
        log.MarkUndone(scale.Id);
        log.Record(context, "patch", $"/apis/apps/v1/namespaces/{ns}/deployments/orders-worker", "application/strategic-merge-patch+json",
            """{"spec":{"template":{"spec":{"containers":[{"name":"worker","resources":{"limits":{"memory":"256Mi"}}}]}}}}""",
            """{"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"orders-worker","namespace":"kubekeel-demo"},"spec":{"replicas":1,"template":{"spec":{"containers":[{"name":"worker","image":"busybox:1.36","resources":{"limits":{"memory":"64Mi"}}}]}}}}""",
            """{"spec":{"template":{"spec":{"containers":[{"name":"worker","resources":{"limits":{"memory":"64Mi"}}}]}}}}""");
        return log;
    }
}

internal sealed class NoBrowser : IExternalBrowser
{
    public void Open(string url) { }
}

internal sealed class NoTerminal : ITerminalLauncher
{
    public IReadOnlyList<(string Value, string Label)> Choices => [("auto", "Automatic")];
    public void Open(IReadOnlyDictionary<string, string> environment, string title, string banner, string terminal = "auto",
        string? customCommand = null, string? run = null) { }
}

/// <summary>The picture size in CSS pixels (saved at twice this, for high-DPI screens).</summary>
internal static class Viewport
{
    public const int Width = 1680;
    public const int Height = 1050;
}
