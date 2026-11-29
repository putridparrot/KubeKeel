using KubeKeel.Editing;

namespace KubeKeel.Core.Tests;

public class YamlTemplatesTests
{
    private static Dictionary<string, string> NoValues => new();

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
    public void EveryTemplate_HasATitle_DefaultsForItsPlaceholders_AndParsesAsKubernetesObjects(string id)
    {
        var template = YamlTemplates.All.Single(t => t.Id == id);

        Assert.False(string.IsNullOrWhiteSpace(template.Title));
        Assert.False(string.IsNullOrWhiteSpace(template.Description));
        Assert.DoesNotContain("# title:", template.Yaml);
        Assert.DoesNotContain("# param", template.Yaml);

        // a built-in can be inserted without typing anything: every placeholder has a default
        Assert.All(template.Parameters, p => Assert.False(string.IsNullOrEmpty(p.Default), $"{{{{{p.Name}}}}} has no default"));
        Assert.All(template.Help.Keys, name => Assert.Contains(template.Parameters, p => p.Name == name)); // no help for a missing one

        var filled = TemplatePlaceholders.Fill(template.Yaml, NoValues);
        Assert.False(TemplatePlaceholders.HasAny(filled));

        var documents = YamlJson.ParseDocuments(filled);
        Assert.NotEmpty(documents);
        Assert.All(documents, d =>
        {
            Assert.False(string.IsNullOrEmpty(d?["apiVersion"]?.GetValue<string>()));
            Assert.False(string.IsNullOrEmpty(d?["kind"]?.GetValue<string>()));
            Assert.False(string.IsNullOrEmpty(d?["metadata"]?["name"]?.GetValue<string>()));
        });
    }

    [Fact]
    public void TheDeployment_FilledIn_UsesTheValuesEverywhere()
    {
        var deployment = YamlTemplates.All.Single(t => t.Id == "deployment");
        var yaml = TemplatePlaceholders.Fill(deployment.Yaml, new Dictionary<string, string> { ["name"] = "shop", ["replicas"] = "3" });

        var doc = YamlJson.ParseDocuments(yaml).Single()!;
        Assert.Equal("shop", doc["metadata"]!["name"]!.GetValue<string>());
        Assert.Equal("shop", doc["spec"]!["selector"]!["matchLabels"]!["app"]!.GetValue<string>());
        Assert.Equal(3L, doc["spec"]!["replicas"]!.GetValue<long>());
        Assert.Equal("nginx:1.27", doc["spec"]!["template"]!["spec"]!["containers"]![0]!["image"]!.GetValue<string>()); // the default
        Assert.Equal("The container image, with a version tag", deployment.Parameters.Single(p => p.Name == "image").Help);
    }

    [Fact]
    public void Parse_TakesTheHeader_AndTheOrderPrefixOff()
    {
        var template = YamlTemplates.Parse("06-poddisruptionbudget", "# title: PDB\n# description: Keeps pods up\n# param app: The pods' label\n# a tip that stays\nkind: X\n");

        Assert.Equal(("poddisruptionbudget", "PDB", "Keeps pods up"), (template.Id, template.Title, template.Description));
        Assert.Equal("# a tip that stays\nkind: X\n", template.Yaml);
        Assert.Equal("The pods' label", template.Help["app"]);
    }

    [Fact]
    public void Placeholders_AreFoundInOrder_OnceEach_WithTheFirstDefaultGiven()
    {
        var found = TemplatePlaceholders.Find("a: {{ name }}\nb: {{image:nginx:1.27}}\nc: {{name:web}}-x\nd: {{ .Values.helm }}\n");

        Assert.Equal([new TemplateParameter("name", "web", null), new TemplateParameter("image", "nginx:1.27", null)], found);
    }

    [Fact]
    public void Fill_UsesTheValue_ElseTheDefault_AndLeavesOnesWithNeither()
    {
        var filled = TemplatePlaceholders.Fill("{{name:web}} {{name}} {{port:80}} {{tag}} {{ .Values.x }}",
            new Dictionary<string, string> { ["port"] = "8080", ["name"] = "" });

        Assert.Equal("web web 8080 {{tag}} {{ .Values.x }}", filled);
    }

    [Fact]
    public void UserTemplates_AreAdded_ReplaceABuiltInWithTheSameId_AndBrokenOnesAreReported()
    {
        using var temp = new TempKubeConfig();
        File.WriteAllText(Path.Combine(temp.Directory, "sidecar.yaml"), "# title: With a sidecar\n# description: Mine\nkind: Pod\nmetadata:\n  name: {{name}}\n");
        File.WriteAllText(Path.Combine(temp.Directory, "Deployment.yaml"), "# title: Our Deployment\nkind: Deployment\nmetadata:\n  name: x\n");
        File.WriteAllText(Path.Combine(temp.Directory, "broken.yaml"), "# title: Broken\nkind: [ unclosed\n");

        var result = YamlTemplates.Load(temp.Directory);

        Assert.Equal("Our Deployment", result.Templates[0].Title);                      // in the built-in's place
        Assert.Equal(YamlTemplates.All.Count + 1, result.Templates.Count);
        var mine = result.Templates.Single(t => t.Id == "sidecar");
        Assert.Equal(Path.Combine(temp.Directory, "sidecar.yaml"), mine.Source);
        Assert.Equal([new TemplateParameter("name", null, null)], mine.Parameters);
        Assert.StartsWith("broken.yaml:", Assert.Single(result.Errors));
    }

    [Fact]
    public void TheDocsExample_IsAValidTemplate()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "docs", "yaml-templates.md")))
        {
            folder = folder.Parent;
        }

        Assert.NotNull(folder);
        var markdown = File.ReadAllText(Path.Combine(folder.FullName, "docs", "yaml-templates.md")).ReplaceLineEndings("\n");
        var yaml = System.Text.RegularExpressions.Regex.Match(markdown, "```yaml\n(.*?)```", System.Text.RegularExpressions.RegexOptions.Singleline).Groups[1].Value;

        using var temp = new TempKubeConfig();
        File.WriteAllText(Path.Combine(temp.Directory, "api.yaml"), yaml);
        var loaded = YamlTemplates.Load(temp.Directory);

        Assert.Empty(loaded.Errors);
        var template = loaded.Templates.Single(t => t.Id == "api");
        Assert.Equal(["name", "replicas", "image"], template.Parameters.Select(p => p.Name));
        Assert.Equal("The API image, with a version tag", template.Parameters[2].Help);
    }

    [Fact]
    public void Save_WritesAFileNamedAfterTheTitle_ThatLoadsBack()
    {
        using var temp = new TempKubeConfig();
        var folder = Path.Combine(temp.Directory, "templates"); // created on the first save

        var path = YamlTemplates.Save(folder, "Shop: API (prod)", "Our API\r\nwith a sidecar", "kind: Deployment\r\nmetadata:\r\n  name: {{name:shop-api}}\r\n");

        Assert.Equal(Path.Combine(folder, "shop-api-prod.yaml"), path);
        Assert.Equal(path, YamlTemplates.FileFor(folder, "Shop: API (prod)"));
        var saved = YamlTemplates.Load(folder).Templates.Single(t => t.Id == "shop-api-prod");
        Assert.Equal(("Shop: API (prod)", "Our API with a sidecar"), (saved.Title, saved.Description));
        Assert.Equal("kind: Deployment\nmetadata:\n  name: {{name:shop-api}}\n", saved.Yaml);
    }
}
