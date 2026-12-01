using KubeKeel.Editing;
using KubeKeel.Resources;
using static KubeKeel.Core.Tests.FakeKubeApi;

namespace KubeKeel.Core.Tests;

public class SecretMaskingTests
{
    private static KubeObject Secret(string body) => new(Json(body), "Secret", "v1");

    [Fact]
    public void Masked_HidesEveryValue_AndKeepsTheKeys()
    {
        var secret = Secret("""
            {"metadata":{"name":"keys","namespace":"shop"},"type":"Opaque",
             "data":{"API_KEY":"c2VjcmV0","tls.crt":"LS0t"},"stringData":{"plain":"hunter2"}}
            """);

        var yaml = ObjectEditor.EditableYaml(SecretMasking.Masked(secret));

        Assert.DoesNotContain("c2VjcmV0", yaml);
        Assert.DoesNotContain("LS0t", yaml);
        Assert.DoesNotContain("hunter2", yaml);
        Assert.Contains("API_KEY", yaml);
        Assert.Contains("tls.crt", yaml);
        Assert.Contains(SecretMasking.Mask, yaml);
        Assert.Contains("type: Opaque", yaml); // the rest is left alone
    }

    [Fact]
    public void Masked_HidesTheLastAppliedCopyOfTheValues()
    {
        var secret = Secret("""
            {"metadata":{"name":"keys","namespace":"shop","annotations":{
               "kubectl.kubernetes.io/last-applied-configuration":"{\"data\":{\"API_KEY\":\"c2VjcmV0\"}}","team":"payments"}},
             "data":{"API_KEY":"c2VjcmV0"}}
            """);

        var yaml = ObjectEditor.EditableYaml(SecretMasking.Masked(secret));

        Assert.DoesNotContain("c2VjcmV0", yaml);
        Assert.Contains("team: payments", yaml); // other annotations stay
    }

    [Fact]
    public void Masked_LeavesOtherKindsAlone()
    {
        var configMap = new KubeObject(Json("""{"metadata":{"name":"c"},"data":{"greeting":"hello"}}"""), "ConfigMap", "v1");

        Assert.Same(configMap, SecretMasking.Masked(configMap));
    }
}
