namespace KubeKeel.Services;

/// <summary>
/// Lets the command palette (Search, Ctrl+K) ask for things owned by other parts of the window: the layout opens
/// Settings, the header opens a terminal. Also carries single-key shortcuts to whichever list is showing. Per window,
/// like NavigationManager.
/// </summary>
public sealed class AppCommands
{
    /// <summary>The page Ctrl+K was pressed on (an app path), for the palette's "Pin this page".</summary>
    public string? PageBeforeSearch { get; set; }

    public event EventHandler? SettingsRequested;
    public event EventHandler? TerminalRequested;

    /// <summary>A single-key shortcut (l, s, e, Delete, j...) for the page showing; it sets Handled when it acts.</summary>
    public event EventHandler<KeyCommand>? KeyPressed;

    public void OpenSettings() => SettingsRequested?.Invoke(this, EventArgs.Empty);
    public void OpenTerminal() => TerminalRequested?.Invoke(this, EventArgs.Empty);

    /// <returns>True when a page acted on it.</returns>
    public bool Key(string key)
    {
        var command = new KeyCommand(key);
        KeyPressed?.Invoke(this, command);
        return command.Handled;
    }
}

/// <summary>A single-key shortcut: the key as the browser names it ("l", "Delete", "/").</summary>
public sealed class KeyCommand(string key) : EventArgs
{
    public string Key { get; } = key;
    public bool Handled { get; set; }
}
