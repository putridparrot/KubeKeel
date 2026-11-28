using System.ComponentModel;
using System.Diagnostics;
using KubePilot.Clusters;
using KubePilot.Services;

namespace KubePilot.Desktop;

/// <summary>
/// Opens a terminal with KUBECONFIG set, so kubectl and helm in it use the chosen context and namespace. Windows:
/// Windows Terminal (when installed), PowerShell or Command Prompt. macOS: Terminal or iTerm2. Linux: the first
/// terminal found. Any platform: a custom command line.
/// </summary>
internal sealed class ExternalTerminal : ITerminalLauncher
{
    public IReadOnlyList<(string Value, string Label)> Choices =>
        OperatingSystem.IsWindows()
            ? [("auto", "Automatic (Windows Terminal if installed, else PowerShell)"), ("windows-terminal", "Windows Terminal"), ("powershell", "PowerShell"), ("cmd", "Command Prompt"), ("custom", "Custom command")]
            : OperatingSystem.IsMacOS()
                ? [("auto", "Terminal"), ("iterm", "iTerm2"), ("custom", "Custom command")]
                : [("auto", "Automatic (the first terminal found)"), ("custom", "Custom command")];

    public void Open(string kubeconfig, string title, string banner, string terminal = "auto", string? customCommand = null)
    {
        try
        {
            switch (terminal)
            {
                case "custom":
                    OpenCustom(kubeconfig, title, banner, customCommand);
                    break;
                case "windows-terminal" when OperatingSystem.IsWindows():
                    OpenWindowsTerminal(kubeconfig, title, banner, required: true);
                    break;
                case "powershell" when OperatingSystem.IsWindows():
                    OpenPowerShell(kubeconfig, title, banner);
                    break;
                case "cmd" when OperatingSystem.IsWindows():
                    OpenCmd(kubeconfig, title, banner);
                    break;
                case "iterm" when OperatingSystem.IsMacOS():
                    OpenITerm(kubeconfig, banner);
                    break;
                default:
                    if (OperatingSystem.IsWindows())
                    {
                        if (!OpenWindowsTerminal(kubeconfig, title, banner, required: false))
                        {
                            OpenPowerShell(kubeconfig, title, banner);
                        }
                    }
                    else if (OperatingSystem.IsMacOS())
                    {
                        OpenMacTerminal(kubeconfig, banner);
                    }
                    else
                    {
                        OpenLinux(kubeconfig, banner);
                    }

                    break;
            }
        }
        catch (Win32Exception e)
        {
            throw new InvalidOperationException($"Couldn't start the terminal: {e.Message}", e);
        }
    }

    // ---------- Windows ----------

    // Windows Terminal often hands a new tab to an already-open window, which doesn't get our environment, so the
    // tab's PowerShell sets KUBECONFIG itself. wt treats ';' as its own command separator, hence "\;".
    private static bool OpenWindowsTerminal(string kubeconfig, string title, string banner, bool required)
    {
        if (OnPath("wt.exe") is not { } wt)
        {
            return required
                ? throw new InvalidOperationException("Windows Terminal (wt.exe) wasn't found. Install it, or pick another terminal in Settings.")
                : false;
        }

        var shell = OnPath("pwsh.exe") is not null ? "pwsh.exe" : "powershell.exe";
        var command = $"$env:KUBECONFIG = '{PsQuote(kubeconfig)}'; Write-Host '{PsQuote(banner)}' -ForegroundColor Cyan".Replace(";", "\\;");

        var start = new ProcessStartInfo(wt) { UseShellExecute = false, WorkingDirectory = Home };
        foreach (var arg in new[] { "-w", "0", "new-tab", "--title", title, "--suppressApplicationTitle", shell, "-NoExit", "-NoLogo", "-Command", command })
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["KUBECONFIG"] = kubeconfig;
        Process.Start(start);
        return true;
    }

    private static void OpenPowerShell(string kubeconfig, string title, string banner)
    {
        // a console program started from a GUI app gets its own window; PowerShell 7 if it's installed
        var start = new ProcessStartInfo(OnPath("pwsh.exe") ?? "powershell.exe") { UseShellExecute = false, CreateNoWindow = false, WorkingDirectory = Home };
        foreach (var arg in new[] { "-NoExit", "-NoLogo", "-Command", $"$Host.UI.RawUI.WindowTitle = '{PsQuote(title)}'; Write-Host '{PsQuote(banner)}' -ForegroundColor Cyan" })
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["KUBECONFIG"] = kubeconfig;
        Process.Start(start);
    }

    private static void OpenCmd(string kubeconfig, string title, string banner)
    {
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = false, WorkingDirectory = Home };
        start.ArgumentList.Add("/k");
        start.ArgumentList.Add($"title {CmdSafe(title)} & echo {CmdSafe(banner)}");
        start.Environment["KUBECONFIG"] = kubeconfig;
        Process.Start(start);
    }

    // ---------- macOS ----------

    // macOS terminals don't inherit our environment, so the shell they open is told to export it
    private static void OpenMacTerminal(string kubeconfig, string banner) =>
        OsaScript($"tell application \"Terminal\" to do script \"{AppleQuote(ExportScript(kubeconfig, banner))}\"",
            "tell application \"Terminal\" to activate");

    private static void OpenITerm(string kubeconfig, string banner) =>
        OsaScript("tell application \"iTerm\"",
            "activate",
            "set w to (create window with default profile)",
            $"tell current session of w to write text \"{AppleQuote(ExportScript(kubeconfig, banner))}\"",
            "end tell");

    private static void OsaScript(params string[] lines)
    {
        var start = new ProcessStartInfo("osascript") { UseShellExecute = false };
        foreach (var line in lines)
        {
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add(line);
        }

        Process.Start(start);
    }

    // ---------- Linux ----------

    private static void OpenLinux(string kubeconfig, string banner)
    {
        // explicit export: some terminals (gnome-terminal) run shells from a server that doesn't inherit our environment
        var command = $"{ExportScript(kubeconfig, banner)}; exec \"${{SHELL:-bash}}\"";
        foreach (var (program, separator) in new[] { ("x-terminal-emulator", "-e"), ("gnome-terminal", "--"), ("konsole", "-e"), ("xfce4-terminal", "-x"), ("xterm", "-e") })
        {
            if (OnPath(program) is not { } path)
            {
                continue;
            }

            var start = new ProcessStartInfo(path) { UseShellExecute = false };
            foreach (var arg in new[] { separator, "bash", "-c", command })
            {
                start.ArgumentList.Add(arg);
            }

            start.Environment["KUBECONFIG"] = kubeconfig;
            Process.Start(start);
            return;
        }

        throw new InvalidOperationException("No terminal program was found (tried x-terminal-emulator, gnome-terminal, konsole, xfce4-terminal, xterm). Set a custom command in Settings.");
    }

    // ---------- custom ----------

    private static void OpenCustom(string kubeconfig, string title, string banner, string? commandLine)
    {
        var parts = CommandLine.Expand(CommandLine.Split(commandLine ?? ""), kubeconfig, title, banner);
        if (parts.Count == 0)
        {
            throw new InvalidOperationException("No custom terminal command is set. Add one in Settings, or pick another terminal.");
        }

        var start = new ProcessStartInfo(parts[0]) { UseShellExecute = false, CreateNoWindow = false, WorkingDirectory = Home };
        foreach (var arg in parts.Skip(1))
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["KUBECONFIG"] = kubeconfig;
        Process.Start(start);
    }

    // ---------- helpers ----------

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string ExportScript(string kubeconfig, string banner) => $"export KUBECONFIG={ShQuote(kubeconfig)}; clear; echo {ShQuote(banner)}";

    private static string? OnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(dir => Path.Combine(dir, program))
        .FirstOrDefault(File.Exists);

    private static string PsQuote(string text) => text.Replace("'", "''");
    private static string ShQuote(string text) => "'" + text.Replace("'", "'\\''") + "'";
    private static string AppleQuote(string text) => text.Replace("\\", "\\\\").Replace("\"", "\\\"");

    // cmd's special characters (&, |, <, >, ^) escaped with ^ so a title or banner can't run anything
    private static string CmdSafe(string text) => string.Concat(text.Select(c => c is '&' or '|' or '<' or '>' or '^' ? $"^{c}" : c.ToString()));
}
