namespace KubePilot.Services;

/// <summary>Opens the operating system's own terminal with KUBECONFIG set (the host knows how, per platform).</summary>
public interface ITerminalLauncher
{
    /// <summary>The terminals this platform offers, as (setting value, label) for the settings dialog.</summary>
    IReadOnlyList<(string Value, string Label)> Choices { get; }

    /// <param name="kubeconfig">The KUBECONFIG value for the terminal.</param>
    /// <param name="title">The window or tab title.</param>
    /// <param name="banner">A line shown when it opens, e.g. which context and namespace it's on.</param>
    /// <param name="terminal">Which terminal ("auto", "windows-terminal", "powershell", "cmd", "iterm", "custom").</param>
    /// <param name="customCommand">With "custom": the command line (KUBECONFIG is set; {kubeconfig} {title} {banner} are filled in).</param>
    /// <exception cref="InvalidOperationException">No terminal could be started (the message says why).</exception>
    void Open(string kubeconfig, string title, string banner, string terminal = "auto", string? customCommand = null);
}
