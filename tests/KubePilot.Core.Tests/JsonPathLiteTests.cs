using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class JsonPathLiteTests
{
    private static readonly System.Text.Json.JsonElement Doc = Json("""
        {
          "metadata": { "name": "web", "labels": { "app.kubernetes.io/name": "shop" } },
          "spec": { "replicas": 3, "suspend": false, "hosts": ["a.example", "b.example"] },
          "status": {
            "conditions": [
              { "type": "Available", "status": "True", "reason": "MinimumReplicasAvailable" },
              { "type": "Ready", "status": "False", "reason": "Pending" }
            ]
          }
        }
        """);

    [Theory]
    [InlineData(".metadata.name", "web")]
    [InlineData("$.metadata.name", "web")]
    [InlineData("{.metadata.name}", "web")]
    [InlineData(".spec.replicas", "3")]
    [InlineData(".spec.suspend", "false")]
    [InlineData(".spec.hosts[0]", "a.example")]
    [InlineData(".spec.hosts[-1]", "b.example")]
    [InlineData(".spec.hosts[*]", "a.example,b.example")]
    [InlineData(".metadata.labels['app.kubernetes.io/name']", "shop")]
    [InlineData(".status.conditions[?(@.type==\"Ready\")].status", "False")]
    [InlineData(".status.conditions[?(@.type=='Available')].reason", "MinimumReplicasAvailable")]
    [InlineData(".status.conditions[?(@.status!=\"True\")].type", "Ready")]
    [InlineData(".status.conditions[*].type", "Available,Ready")]
    [InlineData(".status.conditions[?(@.reason)].type", "Available,Ready")]
    public void EvaluatesTheCrdPrinterColumnSubset(string path, string expected)
    {
        Assert.Equal(expected, JsonPathLite.EvaluateText(Doc, path));
    }

    [Theory]
    [InlineData(".spec.missing")]
    [InlineData(".spec.hosts[5]")]
    [InlineData(".status.conditions[?(@.type==\"Nope\")].status")]
    [InlineData(".metadata.name.deeper")]
    public void MissingValues_AreNull(string path)
    {
        Assert.Null(JsonPathLite.EvaluateText(Doc, path));
    }

    [Fact]
    public void UnsupportedSyntax_Throws()
    {
        Assert.Throws<FormatException>(() => JsonPathLite.Evaluate(Doc, "spec"));
        Assert.Throws<FormatException>(() => JsonPathLite.Evaluate(Doc, ".spec.hosts[0"));
    }
}
