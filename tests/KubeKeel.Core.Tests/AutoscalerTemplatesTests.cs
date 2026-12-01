using System.Text.Json.Nodes;
using KubeKeel.Editing;

namespace KubeKeel.Core.Tests;

/// <summary>The KEDA and VPA starter manifests: what each fills in to, with its defaults or with values given.</summary>
public class AutoscalerTemplatesTests
{
    private static IReadOnlyList<JsonNode?> Fill(string id, Dictionary<string, string>? values = null)
    {
        var template = YamlTemplates.All.Single(t => t.Id == id);
        return YamlJson.ParseDocuments(TemplatePlaceholders.Fill(template.Yaml, values ?? new Dictionary<string, string>()));
    }

    private static string Str(JsonNode? node) => node!.GetValue<string>();

    [Fact]
    public void Prometheus_KeepsTheQueryWhole_AndTheThresholdAString()
    {
        var doc = Fill("keda-prometheus").Single()!;

        Assert.Equal(("keda.sh/v1alpha1", "ScaledObject"), (Str(doc["apiVersion"]), Str(doc["kind"])));
        var trigger = doc["spec"]!["triggers"]![0]!;
        Assert.Equal("prometheus", Str(trigger["type"]));
        Assert.Equal("sum(rate(http_requests_total{namespace=\"default\",service=\"my-app\"}[2m]))", Str(trigger["metadata"]!["query"]));
        Assert.Equal("http://prometheus-operated.monitoring.svc:9090", Str(trigger["metadata"]!["serverAddress"]));
        Assert.Equal("20", Str(trigger["metadata"]!["threshold"])); // KEDA wants its metadata as strings
        Assert.Equal(1L, doc["spec"]!["minReplicaCount"]!.GetValue<long>());
    }

    [Fact]
    public void ServiceBus_PairsTheScaledObjectWithItsWorkloadIdentityAuthentication()
    {
        var docs = Fill("keda-servicebus", new() { ["name"] = "billing", ["queue"] = "invoices", ["clientId"] = "1111" });

        Assert.Equal(["TriggerAuthentication", "ScaledObject"], docs.Select(d => Str(d!["kind"])));
        var auth = docs[0]!;
        var scaled = docs[1]!;
        Assert.Equal("billing-servicebus", Str(auth["metadata"]!["name"]));
        Assert.Equal("azure-workload", Str(auth["spec"]!["podIdentity"]!["provider"]));
        Assert.Equal("1111", Str(auth["spec"]!["podIdentity"]!["identityId"]));
        Assert.Equal("billing", Str(scaled["metadata"]!["name"]));
        Assert.Equal("billing-servicebus", Str(scaled["spec"]!["triggers"]![0]!["authenticationRef"]!["name"]));
        Assert.Equal("invoices", Str(scaled["spec"]!["triggers"]![0]!["metadata"]!["queueName"]));
        Assert.Equal(0L, scaled["spec"]!["minReplicaCount"]!.GetValue<long>()); // consumers stop when the queue's empty
    }

    [Fact]
    public void Cron_ScalesToTheBusyCountInTheWindow_AndTheQuietOneOutside()
    {
        var doc = Fill("keda-cron", new() { ["busyReplicas"] = "4", ["timezone"] = "Europe/Paris" }).Single()!;

        var metadata = doc["spec"]!["triggers"]![0]!["metadata"]!;
        Assert.Equal("4", Str(metadata["desiredReplicas"]));
        Assert.Equal(4L, doc["spec"]!["maxReplicaCount"]!.GetValue<long>());
        Assert.Equal(0L, doc["spec"]!["minReplicaCount"]!.GetValue<long>());
        Assert.Equal("Europe/Paris", Str(metadata["timezone"]));
        Assert.Equal("0 8 * * 1-5", Str(metadata["start"]));
    }

    [Fact]
    public void Vpa_StartsInRecommendationOnlyMode_WithBounds()
    {
        var doc = Fill("verticalpodautoscaler").Single()!;

        Assert.Equal(("autoscaling.k8s.io/v1", "VerticalPodAutoscaler"), (Str(doc["apiVersion"]), Str(doc["kind"])));
        Assert.Equal("Off", Str(doc["spec"]!["updatePolicy"]!["updateMode"])); // a string: unquoted, YAML 1.1 could read Off as false
        var policy = doc["spec"]!["resourcePolicy"]!["containerPolicies"]![0]!;
        Assert.Equal("50m", Str(policy["minAllowed"]!["cpu"]));
        Assert.Equal("2Gi", Str(policy["maxAllowed"]!["memory"]));
        Assert.Equal("Deployment", Str(doc["spec"]!["targetRef"]!["kind"]));
    }

    [Fact]
    public void EachSaysWhatItNeedsInstalled()
    {
        foreach (var id in new[] { "keda-prometheus", "keda-servicebus", "keda-cron" })
        {
            Assert.Contains("Needs KEDA", YamlTemplates.All.Single(t => t.Id == id).Description);
        }

        Assert.Contains("Needs the VPA", YamlTemplates.All.Single(t => t.Id == "verticalpodautoscaler").Description);
    }
}
