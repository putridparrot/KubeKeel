using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class LabelSelectorTests
{
    private static readonly Dictionary<string, string> Labels = new() { ["app"] = "web", ["tier"] = "frontend", ["track"] = "stable" };

    [Theory]
    [InlineData("""{"app":"web"}""", true)]                       // plain map (Service)
    [InlineData("""{"app":"api"}""", false)]
    [InlineData("""{"matchLabels":{"app":"web","tier":"frontend"}}""", true)]
    [InlineData("""{"matchLabels":{"app":"web","tier":"backend"}}""", false)]
    [InlineData("""{"matchExpressions":[{"key":"tier","operator":"In","values":["frontend","edge"]}]}""", true)]
    [InlineData("""{"matchExpressions":[{"key":"tier","operator":"NotIn","values":["frontend"]}]}""", false)]
    [InlineData("""{"matchExpressions":[{"key":"canary","operator":"NotIn","values":["true"]}]}""", true)]
    [InlineData("""{"matchExpressions":[{"key":"track","operator":"Exists"}]}""", true)]
    [InlineData("""{"matchExpressions":[{"key":"track","operator":"DoesNotExist"}]}""", false)]
    [InlineData("""{"matchLabels":{"app":"web"},"matchExpressions":[{"key":"track","operator":"In","values":["canary"]}]}""", false)]
    [InlineData("""{}""", false)]                                  // empty never matches here
    [InlineData("""{"matchLabels":{}}""", false)]
    public void Matches(string selector, bool expected)
    {
        Assert.Equal(expected, LabelSelector.Matches(Json(selector), Labels));
    }

    [Fact]
    public void PodSelectorOf_KnowsWorkloadsAndServices()
    {
        var deployment = new KubeObject(Json("""{"metadata":{"name":"d"},"spec":{"selector":{"matchLabels":{"app":"web"}}}}"""), "Deployment", "apps/v1");
        var service = new KubeObject(Json("""{"metadata":{"name":"s"},"spec":{"selector":{"app":"web"}}}"""), "Service", "v1");
        var configMap = new KubeObject(Json("""{"metadata":{"name":"c"}}"""), "ConfigMap", "v1");

        Assert.True(LabelSelector.Matches(LabelSelector.PodSelectorOf(deployment)!.Value, Labels));
        Assert.True(LabelSelector.Matches(LabelSelector.PodSelectorOf(service)!.Value, Labels));
        Assert.Null(LabelSelector.PodSelectorOf(configMap));
    }
}
