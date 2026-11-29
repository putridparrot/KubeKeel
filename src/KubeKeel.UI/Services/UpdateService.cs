using KubeKeel.Settings;
using KubeKeel.Updates;

namespace KubeKeel.Services;

/// <summary>
/// Checks for a newer release (a little after start-up, then every 12 hours) while the "Check for updates" setting is
/// on, and holds the result for the status bar.
/// </summary>
public sealed class UpdateService(ISettingsService settings)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private int _started;

    public AvailableUpdate? Available { get; private set; }

    public event EventHandler? Changed;

    /// <summary>Starts the background checks (once; later calls do nothing).</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            _ = LoopAsync();
        }
    }

    private async Task LoopAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(10)); // not while the app is starting up
        var checker = new UpdateChecker(Http, AppIdentity.Repository, AppIdentity.Version);
        while (true)
        {
            // a Store install is updated by the Store: never check GitHub
            var found = settings.Current.CheckForUpdates && !AppIdentity.IsStoreInstall ? await checker.CheckAsync() : null;
            if (found != Available)
            {
                Available = found;
                Changed?.Invoke(this, EventArgs.Empty);
            }

            await Task.Delay(UpdateChecker.Interval);
        }
    }
}
