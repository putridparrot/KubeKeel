namespace KubeKeel.Services;

/// <summary>
/// Lets the command palette (Search, Ctrl+K) ask for things owned by other parts of the window: the layout opens
/// Settings, the header opens a terminal. Per window, like NavigationManager.
/// </summary>
public sealed class AppCommands
{
    public event EventHandler? SettingsRequested;
    public event EventHandler? TerminalRequested;

    public void OpenSettings() => SettingsRequested?.Invoke(this, EventArgs.Empty);
    public void OpenTerminal() => TerminalRequested?.Invoke(this, EventArgs.Empty);
}
