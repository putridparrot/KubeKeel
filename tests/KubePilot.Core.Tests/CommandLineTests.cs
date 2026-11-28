using KubePilot.Clusters;

namespace KubePilot.Core.Tests;

public class CommandLineTests
{
    [Theory]
    [InlineData("wezterm start", new[] { "wezterm", "start" })]
    [InlineData("\"C:\\Program Files\\Alacritty\\alacritty.exe\" -e pwsh", new[] { "C:\\Program Files\\Alacritty\\alacritty.exe", "-e", "pwsh" })]
    [InlineData("  kitty   --title \"my cluster\"  ", new[] { "kitty", "--title", "my cluster" })]
    [InlineData("app \"\"", new[] { "app", "" })]
    [InlineData("", new string[0])]
    public void Split_KeepsQuotedPartsTogether(string commandLine, string[] expected)
    {
        Assert.Equal(expected, CommandLine.Split(commandLine));
    }

    [Fact]
    public void Expand_FillsPlaceholders()
    {
        Assert.Equal(["alacritty", "--title", "KubePilot: dev", "-e", "env", "KUBECONFIG=/k"],
            CommandLine.Expand(["alacritty", "--title", "{title}", "-e", "env", "KUBECONFIG={kubeconfig}"], "/k", "KubePilot: dev", "b"));
    }
}
