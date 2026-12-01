using System.ComponentModel;
using System.Diagnostics;
using KubeKeel.Clusters;
using KubeKeel.Services;

namespace KubeKeel.Desktop;

/// <summary>
/// Opens a terminal with KUBECONFIG (and a sign-in profile's variables) set, so kubectl and helm in it use the chosen
/// context and namespace. Windows: Windows Terminal (when installed), PowerShell or Command Prompt. macOS: Terminal or
/// iTerm2. Linux: the first terminal found. Any platform: a custom command line.
/// </summary>
internal sealed class ExternalTerminal : ITerminalLauncher
{
    public IReadOnlyList<(string Value, string Label)> Choices =>
        OperatingSystem.IsWindows()
            ? [("auto", "Automatic (Windows Terminal if installed, else PowerShell)"), ("windows-terminal", "Windows Terminal"), ("powershell", "PowerShell"), ("cmd", "Command Prompt"), ("custom", "Custom command")]
            : OperatingSystem.IsMacOS()
                ? [("auto", "Terminal"), ("iterm", "iTerm2"), ("custom", "Custom command")]
                : [("auto", "Automatic (the first terminal found)"), ("custom", "Custom command")];

    public void Open(IReadOnlyDictionary<string, string> environment, string title, string banner, string terminal = "auto",
        string? customCommand = null, string? run = null)
    {
        try
        {
            switch (terminal)
            {
                case "custom":
                    OpenCustom(environment, title, banner, customCommand);
                    break;
                case "windows-terminal" when OperatingSystem.IsWindows():
                    OpenWindowsTerminal(environment, title, banner, run, required: true);
                    break;
                case "powershell" when OperatingSystem.IsWindows():
                    OpenPowerShell(environment, title, banner, run);
                    break;
                case "cmd" when OperatingSystem.IsWindows():
                    OpenCmd(environment, title, banner, run);
                    break;
                case "iterm" when OperatingSystem.IsMacOS():
                    OpenITerm(environment, banner, run);
                    break;
                default:
                    if (OperatingSystem.IsWindows())
                    {
                        if (!OpenWindowsTerminal(environment, title, banner, run, required: false))
                        {
                            OpenPowerShell(environment, title, banner, run);
                        }
                    }
                    else if (OperatingSystem.IsMacOS())
                    {
                        OpenMacTerminal(environment, banner, run);
                    }
                    else
                    {
                        OpenLinux(environment, banner, run);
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
    // tab's PowerShell sets the variables itself. wt treats ';' as its own command separator, hence "\;".
    private static bool OpenWindowsTerminal(IReadOnlyDictionary<string, string> environment, string title, string banner, string? run, bool required)
    {
        if (OnPath("wt.exe") is not { } wt)
        {
            return required
                ? throw new InvalidOperationException("Windows Terminal (wt.exe) wasn't found. Install it, or pick another terminal in Settings.")
                : false;
        }

        var shell = OnPath("pwsh.exe") is not null ? "pwsh.exe" : "powershell.exe";
        var command = (PsSetVariables(environment) + $"Write-Host '{PsQuote(banner)}' -ForegroundColor Cyan" + PsRun(run)).Replace(";", "\\;");

        var start = new ProcessStartInfo(wt) { UseShellExecute = false, WorkingDirectory = Home };
        foreach (var arg in new[] { "-w", "0", "new-tab", "--title", title, "--suppressApplicationTitle", shell, "-NoExit", "-NoLogo", "-Command", command })
        {
            start.ArgumentList.Add(arg);
        }

        SetVariables(start, environment);
        Process.Start(start);
        return true;
    }

    private static void OpenPowerShell(IReadOnlyDictionary<string, string> environment, string title, string banner, string? run)
    {
        // a console program started from a GUI app gets its own window; PowerShell 7 if it's installed
        var start = new ProcessStartInfo(OnPath("pwsh.exe") ?? "powershell.exe") { UseShellExecute = false, CreateNoWindow = false, WorkingDirectory = Home };
        foreach (var arg in new[] { "-NoExit", "-NoLogo", "-Command", $"$Host.UI.RawUI.WindowTitle = '{PsQuote(title)}'; Write-Host '{PsQuote(banner)}' -ForegroundColor Cyan{PsRun(run)}" })
        {
            start.ArgumentList.Add(arg);
        }

        SetVariables(start, environment);
        Process.Start(start);
    }

    private static void OpenCmd(IReadOnlyDictionary<string, string> environment, string title, string banner, string? run)
    {
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = false, WorkingDirectory = Home };
        start.ArgumentList.Add("/k");
        start.ArgumentList.Add($"title {CmdSafe(title)} & echo {CmdSafe(banner)}{(run is null ? "" : $" & {run}")}");
        SetVariables(start, environment);
        Process.Start(start);
    }

    // ---------- macOS ----------

    // macOS terminals don't inherit our environment, so the shell they open is told to export it
    private static void OpenMacTerminal(IReadOnlyDictionary<string, string> environment, string banner, string? run) =>
        OsaScript($"tell application \"Terminal\" to do script \"{AppleQuote(ExportScript(environment, banner, run))}\"",
            "tell application \"Terminal\" to activate");

    private static void OpenITerm(IReadOnlyDictionary<string, string> environment, string banner, string? run) =>
        OsaScript("tell application \"iTerm\"",
            "activate",
            "set w to (create window with default profile)",
            $"tell current session of w to write text \"{AppleQuote(ExportScript(environment, banner, run))}\"",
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

    private static void OpenLinux(IReadOnlyDictionary<string, string> environment, string banner, string? run)
    {
        // explicit export: some terminals (gnome-terminal) run shells from a server that doesn't inherit our environment
        var command = $"{ExportScript(environment, banner, run)}; exec \"${{SHELL:-bash}}\"";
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

            SetVariables(start, environment);
            Process.Start(start);
            return;
        }

        throw new InvalidOperationException("No terminal program was found (tried x-terminal-emulator, gnome-terminal, konsole, xfce4-terminal, xterm). Set a custom command in Settings.");
    }

    // ---------- custom ----------

    private static void OpenCustom(IReadOnlyDictionary<string, string> environment, string title, string banner, string? commandLine)
    {
        var parts = CommandLine.Expand(CommandLine.Split(commandLine ?? ""), environment.GetValueOrDefault("KUBECONFIG") ?? "", title, banner);
        if (parts.Count == 0)
        {
            throw new InvalidOperationException("No custom terminal command is set. Add one in Settings, or pick another terminal.");
        }

        var start = new ProcessStartInfo(parts[0]) { UseShellExecute = false, CreateNoWindow = false, WorkingDirectory = Home };
        foreach (var arg in parts.Skip(1))
        {
            start.ArgumentList.Add(arg);
        }

        SetVariables(start, environment);
        Process.Start(start);
    }

    // ---------- helpers ----------

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static void SetVariables(ProcessStartInfo start, IReadOnlyDictionary<string, string> environment)
    {
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }
    }

    private static string PsSetVariables(IReadOnlyDictionary<string, string> environment) =>
        string.Concat(environment.Select(p => $"$env:{p.Key} = '{PsQuote(p.Value)}'; "));

    private static string PsRun(string? run) => run is null ? "" : $"; {run}";

    private static string ExportScript(IReadOnlyDictionary<string, string> environment, string banner, string? run) =>
        string.Concat(environment.Select(p => $"export {p.Key}={ShQuote(p.Value)}; ")) + $"clear; echo {ShQuote(banner)}" + (run is null ? "" : $"; {run}");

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
