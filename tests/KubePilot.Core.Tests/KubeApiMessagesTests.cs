using KubePilot.Api;

namespace KubePilot.Core.Tests;

public class KubeApiMessagesTests
{
    [Fact]
    public void StrictUnknownField_KeepsOnlyTheField()
    {
        // as returned by a real API server for a JSON Patch with fieldValidation=Strict
        const string message = """
            "" is invalid: patch: Invalid value: "{\"apiVersion\":\"v1\",\"data\":{\"a\":\"1\"},\"kind\":\"ConfigMap\",\"metadata\":{\"bogusField\":\"x\",\"name\":\"probe\"}}": strict decoding error: unknown field "metadata.bogusField"
            """;

        Assert.Equal("Unknown field: metadata.bogusField (check the spelling and indentation)", KubeApiMessages.Simplify(message));
    }

    [Fact]
    public void SeveralUnknownFields_AreListed()
    {
        const string message = """strict decoding error: unknown field "spec.replcas", unknown field "spec.tempalte" """;

        Assert.Equal("Unknown fields: spec.replcas, spec.tempalte (check the spelling and indentation)", KubeApiMessages.Simplify(message));
    }

    [Fact]
    public void OtherStrictErrors_KeepTheirDetail()
    {
        Assert.Equal("Invalid field: duplicate field \"replicas\"",
            KubeApiMessages.Simplify("x: strict decoding error: duplicate field \"replicas\""));
    }

    [Fact]
    public void EmbeddedJson_IsElided()
    {
        const string message = """Deployment.apps "web" is invalid: patch: Invalid value: "{\"spec\":{\"replicas\":\"x\"}}": json: cannot unmarshal string""";

        Assert.Equal("""Deployment.apps "web" is invalid: patch: Invalid value: <object>: json: cannot unmarshal string""", KubeApiMessages.Simplify(message));
    }

    [Fact]
    public void OrdinaryMessages_AreUnchanged()
    {
        const string message = "Deployment.apps \"web\" is invalid: spec.replicas: Invalid value: -1: must be greater than or equal to 0";

        Assert.Equal(message, KubeApiMessages.Simplify(message));
    }
}
