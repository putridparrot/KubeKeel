using System.Text.Json;
using System.Text.Json.Nodes;
using KubePilot.Editing;
using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class YamlJsonTests
{
    [Theory]
    [InlineData("v: 42", "42")]
    [InlineData("v: -7", "-7")]
    [InlineData("v: 0.5", "0.5")]
    [InlineData("v: 1e3", "1000")]
    [InlineData("v: 0x1F", "31")]
    [InlineData("v: 0o17", "15")]
    [InlineData("v: true", "true")]
    [InlineData("v: False", "false")]
    [InlineData("v: null", "null")]
    [InlineData("v: ~", "null")]
    [InlineData("v:", "null")]
    [InlineData("v: \"42\"", "\"42\"")]
    [InlineData("v: 'true'", "\"true\"")]
    [InlineData("v: yes", "\"yes\"")]       // YAML 1.2: not a bool
    [InlineData("v: on", "\"on\"")]
    [InlineData("v: .inf", "\".inf\"")]     // JSON has no infinity
    [InlineData("v: 1.2.3", "\"1.2.3\"")]
    [InlineData("v: !!str 42", "\"42\"")]
    [InlineData("v: hello world", "\"hello world\"")]
    public void Scalars_UseYaml12CoreTyping(string yaml, string expectedJson)
    {
        var node = YamlJson.ParseSingle(yaml)!;

        Assert.Equal(expectedJson, node["v"]?.ToJsonString() ?? "null");
    }

    [Fact]
    public void BlockScalars_AreStrings()
    {
        var node = YamlJson.ParseSingle("""
            literal: |
              line 1
              line 2
            folded: >
              42
            """)!;

        Assert.Equal("line 1\nline 2\n", node["literal"]!.GetValue<string>());
        Assert.Equal("42", node["folded"]!.GetValue<string>()); // a string, not a number (no trailing newline: it ends the document)
    }

    [Fact]
    public void NestedMappingsAndSequences()
    {
        var node = YamlJson.ParseSingle("""
            spec:
              replicas: 3
              ports:
                - port: 80
                  name: http
                - 443
            """)!;

        Assert.Equal("""{"spec":{"replicas":3,"ports":[{"port":80,"name":"http"},443]}}""", node.ToJsonString());
    }

    [Fact]
    public void MultipleDocuments_SkippingEmptyOnes()
    {
        var documents = YamlJson.ParseDocuments("""
            a: 1
            ---
            ---
            b: 2
            """);

        Assert.Equal(2, documents.Count);
        Assert.Equal(2, documents[1]!["b"]!.GetValue<long>());
    }

    [Fact]
    public void ParseSingle_RejectsEmptyAndMultiple()
    {
        Assert.Throws<YamlParseException>(() => YamlJson.ParseSingle(""));
        Assert.Throws<YamlParseException>(() => YamlJson.ParseSingle("a: 1\n---\nb: 2"));
    }

    [Theory]
    [InlineData("a: 1\nb: [unclosed\nc: 3", 2)]   // YamlDotNet fails without a position here; we find it ourselves
    [InlineData("a: 1\n  b: 2", 2)]
    [InlineData("a: 1\nkey: \"unterminated", 2)]
    public void SyntaxErrors_ReportTheLine(string yaml, long line)
    {
        var error = Assert.Throws<YamlParseException>(() => YamlJson.ParseSingle(yaml));

        Assert.Equal(line, error.Line);
        Assert.Contains("line", error.Message);
    }

    [Fact]
    public void DuplicateKeys_AreAnError()
    {
        Assert.Throws<YamlParseException>(() => YamlJson.ParseSingle("a: 1\na: 2"));
    }

    [Fact]
    public void KubeObjectYaml_RoundTripsExactly_IncludingStringsThatLookLikeOtherTypes()
    {
        const string json = """
            {"apiVersion":"v1","kind":"ConfigMap",
             "metadata":{"name":"tricky","labels":{"enabled":"true","version":"1.10","port":"8080","octal":"0777","empty":"","n":"null","sci":"1e3","yes":"yes"}},
             "data":{"multi":"line 1\nline 2\n","colon":"a: b","hash":"#not a comment","dash":"- not a list","space":" leading","quote":"it's \"quoted\""},
             "spec":{"replicas":3,"ratio":0.25,"flag":false,"none":null,"list":[1,"2",{"k":"v"}]}}
            """;
        var item = new KubeObject(Json(json));

        var roundTripped = YamlJson.ParseSingle(item.ToYaml());

        Assert.True(JsonPatch.AreEqual(JsonNode.Parse(json), roundTripped), roundTripped?.ToJsonString());
    }
}
