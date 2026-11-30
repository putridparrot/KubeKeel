using Bunit;
using KubeKeel.Components.Layout;
using KubeKeel.Services;

namespace KubeKeel.UI.Tests;

public class KeyboardShortcutTests : UiTest
{
    [Fact]
    public void AKey_GoesToWhicheverPageHandlesIt()
    {
        var commands = new AppCommands();
        Assert.False(commands.Key("l")); // no list showing: nobody acts

        string? seen = null;
        commands.KeyPressed += (_, c) =>
        {
            seen = c.Key;
            c.Handled = true;
        };

        Assert.True(commands.Key("Delete"));
        Assert.Equal("Delete", seen);
    }

    [Fact]
    public void TheHelp_ListsTheListKeys_AndClosesOnEscape()
    {
        var closed = false;
        var cut = Render<KeyboardHelp>(p => p.Add(h => h.OnClose, () => closed = true));

        var text = cut.Find(".kp-keys").TextContent;
        foreach (var expected in new[] { "Logs", "Shell", "YAML", "Map", "Delete", "Filter the list", "Ctrl", "Back / forward" })
        {
            Assert.Contains(expected, text);
        }

        cut.Find(".kp-keys").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
        Assert.True(closed);
    }
}
