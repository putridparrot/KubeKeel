using KubeKeel.Resources;

namespace KubeKeel.Core.Tests;

public class CommandSearchTests
{
    private sealed record Cmd(string Title, params string[] Keywords);

    private static readonly Cmd[] Commands =
    [
        new("Go to Overview"),
        new("Go to Port Forwards", "port-forward", "tunnel"),
        new("Go to Pods", "po", "pods"),
        new("Go to Deployments", "deploy", "deployments.apps"),
        new("Logs: follow pods matching \"api\""),
        new("Switch cluster: docker-desktop", "context"),
        new("Switch cluster: prod-eu", "context"),
        new("Theme: Dark"),
    ];

    private static string[] Titles(string query) =>
        CommandSearch.Match(Commands, query, c => c.Title, c => c.Keywords).Select(c => c.Title).ToArray();

    [Fact]
    public void EveryWordMustMatch_InTheTitleOrKeywords()
    {
        Assert.Equal(["Switch cluster: prod-eu"], Titles("switch prod"));
        // a keyword match each, equally good: the shorter title first
        Assert.Equal(["Switch cluster: prod-eu", "Switch cluster: docker-desktop"], Titles("context"));
        Assert.Empty(Titles("switch nothing"));
    }

    [Fact]
    public void AWordStartingTheQuery_RanksAboveAMatchInside()
    {
        Assert.Equal("Go to Port Forwards", Titles("port")[0]); // "port" starts a word in the title
        Assert.Equal("Go to Pods", Titles("po")[0]); // a short name, exactly
    }

    [Fact]
    public void TitleStart_RanksFirst()
    {
        Assert.Equal("Theme: Dark", Titles("theme")[0]);
        Assert.Equal("Logs: follow pods matching \"api\"", Titles("logs")[0]);
    }

    [Fact]
    public void EmptyQuery_MatchesNothing() => Assert.Empty(Titles("  "));

    [Fact]
    public void Max_LimitsTheResults() =>
        Assert.Single(CommandSearch.Match(Commands, "go", c => c.Title, max: 1));
}
