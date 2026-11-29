using KubeKeel.Editing;

namespace KubeKeel.Core.Tests;

public class YamlTemplatesTests
{
    [Fact]
    public void Templates_AreEmbedded_InFileOrder()
    {
        var ids = YamlTemplates.All.Select(t => t.Id).ToList();

        Assert.True(ids.Count >= 15);
        Assert.Equal("deployment", ids[0]);
        Assert.Contains("poddisruptionbudget", ids);
    }

    public static TheoryData<string> Ids => new(YamlTemplates.All.Select(t => t.Id));

    [Theory]
    [MemberData(nameof(Ids))]
    public void EveryTemplate_HasATitle_AndParsesAsKubernetesObjects(string id)
    {
        var template = YamlTemplates.All.Single(t => t.Id == id);

        Assert.False(string.IsNullOrWhiteSpace(template.Title));
        Assert.False(string.IsNullOrWhiteSpace(template.Description));
        Assert.DoesNotContain("# title:", template.Yaml);

        var documents = YamlJson.ParseDocuments(template.Yaml);
        Assert.NotEmpty(documents);
        Assert.All(documents, d =>
        {
            Assert.False(string.IsNullOrEmpty(d?["apiVersion"]?.GetValue<string>()));
            Assert.False(string.IsNullOrEmpty(d?["kind"]?.GetValue<string>()));
            Assert.False(string.IsNullOrEmpty(d?["metadata"]?["name"]?.GetValue<string>()));
        });
    }

    [Fact]
    public void Parse_TakesTheHeader_AndTheOrderPrefixOff()
    {
        var template = YamlTemplates.Parse("06-poddisruptionbudget", "# title: PDB\n# description: Keeps pods up\n# a tip that stays\nkind: X\n");

        Assert.Equal(("poddisruptionbudget", "PDB", "Keeps pods up"), (template.Id, template.Title, template.Description));
        Assert.Equal("# a tip that stays\nkind: X\n", template.Yaml);
    }
}
