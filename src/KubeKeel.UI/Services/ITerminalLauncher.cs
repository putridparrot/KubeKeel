namespace KubeKeel.Services;

/// <summary>Opens the operating system's own terminal with KUBECONFIG set (the host knows how, per platform).</summary>
public interface ITerminalLauncher
{
    /// <summary>The terminals this platform offers, as (setting value, label) for the settings dialog.</summary>
    IReadOnlyList<(string Value, string Label)> Choices { get; }

    /// <param name="environment">
    /// Variables for the terminal: KUBECONFIG, and a sign-in profile's (AZURE_CONFIG_DIR, AWS_PROFILE...) when the
    /// context has one, so kubectl, helm and the cloud CLI there sign in as KubeKeel does.
    /// </param>
    /// <param name="title">The window or tab title.</param>
    /// <param name="banner">A line shown when it opens, e.g. which context and namespace it's on.</param>
    /// <param name="terminal">Which terminal ("auto", "windows-terminal", "powershell", "cmd", "iterm", "custom").</param>
    /// <param name="customCommand">With "custom": the command line (the variables are set; {kubeconfig} {title} {banner} are filled in).</param>
    /// <param name="run">A command to run once it's open (e.g. "az login"); null for none. Not used with "custom".</param>
    /// <exception cref="InvalidOperationException">No terminal could be started (the message says why).</exception>
    void Open(IReadOnlyDictionary<string, string> environment, string title, string banner, string terminal = "auto",
        string? customCommand = null, string? run = null);
}
