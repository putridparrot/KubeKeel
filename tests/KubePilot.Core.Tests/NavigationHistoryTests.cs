using KubePilot.Navigation;

namespace KubePilot.Core.Tests;

public class NavigationHistoryTests
{
    private static NavigationHistory With(params string[] urls)
    {
        var history = new NavigationHistory();
        foreach (var url in urls)
        {
            history.Visited(url, "ctx", "ns");
        }

        return history;
    }

    [Fact]
    public void BackThenForward_ReturnsToEachStep()
    {
        var history = With("/r/deployments", "/r/pods");

        Assert.Equal("/r/deployments", history.Back()?.Url);
        history.Visited("/r/deployments", "ctx", "ns"); // the navigation Back asked for
        Assert.Equal((false, true), (history.CanGoBack, history.CanGoForward));

        Assert.Equal("/r/pods", history.Forward()?.Url);
        history.Visited("/r/pods", "ctx", "ns");
        Assert.Equal((true, false), (history.CanGoBack, history.CanGoForward));
    }

    [Fact]
    public void NewStepAfterGoingBack_DropsTheForwardSteps()
    {
        var history = With("/a", "/b", "/c");
        history.Back();
        history.Visited("/b", "ctx", "ns");

        history.Visited("/d", "ctx", "ns");

        Assert.False(history.CanGoForward);
        Assert.Equal("/b", history.Previous?.Url);
    }

    [Fact]
    public void PickingARow_UpdatesTheCurrentStep_WithoutAddingOne()
    {
        var history = With("/r/deployments");
        history.ReplaceCurrentUrl("/r/deployments?select=ns%2Fapi");
        history.Visited("/r/pods?select=ns%2Fapi-1", "ctx", "ns");

        Assert.Equal("/r/deployments?select=ns%2Fapi", history.Back()?.Url);
        Assert.False(history.CanGoBack);
    }

    [Fact]
    public void WebViewGoingBackByItself_MovesInsteadOfAdding()
    {
        var history = With("/a", "/b");

        history.Visited("/a", "ctx", "ns"); // e.g. the mouse back button

        Assert.Equal((false, true), (history.CanGoBack, history.CanGoForward));
    }

    [Fact]
    public void SameAddressAgain_IsNotAStep()
    {
        var history = With("/a", "/a/");

        Assert.False(history.CanGoBack);
    }

    [Fact]
    public void NamespaceChange_IsRestoredWhenComingBack()
    {
        var history = With("/r/pods");
        history.NamespaceChanged("ctx", "contract");
        history.NamespaceChanged("other-context", "ignored");
        history.Visited("/r/services", "ctx", "account");

        Assert.Equal("contract", history.Back()?.Namespace);
    }

    [Fact]
    public void KeepsOnlyTheLatestSteps()
    {
        var history = new NavigationHistory(limit: 3);
        foreach (var url in new[] { "/1", "/2", "/3", "/4" })
        {
            history.Visited(url, null, null);
        }

        Assert.Equal("/3", history.Back()?.Url);
        history.Visited("/3", null, null);
        Assert.Equal("/2", history.Back()?.Url);
        history.Visited("/2", null, null);
        Assert.False(history.CanGoBack);
    }
}
