namespace KubePilot.Services;

/// <summary>
/// Whether the app is currently dark (the effective theme: with "System" it's whatever the OS says), for parts
/// FluentUI doesn't theme itself, such as the Monaco editors. Set by the layout's FluentDesignTheme.
/// </summary>
public sealed class ThemeState
{
    public bool IsDark { get; private set; }

    public event EventHandler? Changed;

    public string MonacoTheme => IsDark ? "vs-dark" : "vs";

    public void Set(bool isDark)
    {
        if (isDark != IsDark)
        {
            IsDark = isDark;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }
}
