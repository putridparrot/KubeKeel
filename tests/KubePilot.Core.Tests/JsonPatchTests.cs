using System.Text.Json.Nodes;
using KubePilot.Editing;

namespace KubePilot.Core.Tests;

public class JsonPatchTests
{
    private static string[] Ops(string from, string to) =>
        JsonPatch.Diff(JsonNode.Parse(from), JsonNode.Parse(to)).Select(o => o.ToString()).ToArray();

    [Fact]
    public void IdenticalDocuments_HaveNoOperations()
    {
        Assert.Empty(Ops("""{"a":{"b":[1,2]}}""", """{"a":{"b":[1,2]}}"""));
    }

    [Fact]
    public void ObjectKeys_AreAddedRemovedAndReplaced()
    {
        Assert.Equal(
            ["replace /spec/replicas = 3", "remove /spec/paused", "add /spec/minReadySeconds = 5"],
            Ops("""{"spec":{"replicas":1,"paused":true}}""", """{"spec":{"replicas":3,"minReadySeconds":5}}"""));
    }

    [Fact]
    public void EqualLengthArrays_AreDiffedPerElement()
    {
        Assert.Equal(
            ["replace /spec/containers/1/image = \"nginx:1.27\""],
            Ops("""{"spec":{"containers":[{"name":"a","image":"x"},{"name":"b","image":"nginx:1.25"}]}}""",
                """{"spec":{"containers":[{"name":"a","image":"x"},{"name":"b","image":"nginx:1.27"}]}}"""));
    }

    [Fact]
    public void DifferentLengthArrays_AreReplacedWhole()
    {
        Assert.Equal(["replace /args = [\"a\",\"b\",\"c\"]"], Ops("""{"args":["a","b"]}""", """{"args":["a","b","c"]}"""));
    }

    [Fact]
    public void KeysAreEscapedAsJsonPointers()
    {
        Assert.Equal(
            ["replace /metadata/labels/app.kubernetes.io~1name = \"shop\"", "add /metadata/labels/a~0b = \"1\""],
            Ops("""{"metadata":{"labels":{"app.kubernetes.io/name":"web"}}}""",
                """{"metadata":{"labels":{"app.kubernetes.io/name":"shop","a~b":"1"}}}"""));
    }

    [Fact]
    public void Numbers_CompareByValue()
    {
        Assert.Empty(Ops("""{"a":1}""", """{"a":1.0}"""));
        Assert.Single(Ops("""{"a":1}""", """{"a":"1"}""")); // a string is a different value
    }

    [Fact]
    public void TypeChanges_AreReplaced()
    {
        Assert.Equal(["replace /a = {\"b\":1}"], Ops("""{"a":[1]}""", """{"a":{"b":1}}"""));
        Assert.Equal(["replace /a = null"], Ops("""{"a":1}""", """{"a":null}"""));
    }

    [Fact]
    public void Serialize_OmitsValueForRemove()
    {
        var json = JsonPatch.Serialize(
        [
            new JsonPatchOperation(JsonPatchOperation.Test, "/metadata/resourceVersion", JsonValue.Create("5")),
            new JsonPatchOperation(JsonPatchOperation.Remove, "/spec/paused"),
            new JsonPatchOperation(JsonPatchOperation.Add, "/spec/x", null)
        ]);

        Assert.Equal(
            """[{"op":"test","path":"/metadata/resourceVersion","value":"5"},{"op":"remove","path":"/spec/paused"},{"op":"add","path":"/spec/x","value":null}]""",
            json);
    }
}
