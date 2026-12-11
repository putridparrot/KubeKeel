using KubeKeel.Insights;

namespace KubeKeel.Core.Tests;

public class InsightRuleTextTests
{
    [Fact]
    public void EveryBuiltIn_HasItsOwnText_WhichReadsBackAsTheSameRule()
    {
        foreach (var rule in InsightRules.Load(null).Rules)
        {
            Assert.NotNull(rule.Yaml);
            var again = Assert.Single(InsightRules.Parse(rule.Yaml!, "copy"));
            Assert.Equal(rule.Id, again.Id);
            Assert.Equal(rule.Title, again.Title);
            Assert.Equal(rule.Message, again.Message);
            Assert.Equal(rule.Why, again.Why);
            Assert.Equal(rule.Fix, again.Fix);
            Assert.Equal(rule.Autofix?.Patch, again.Autofix?.Patch);
            Assert.Equal(rule.Kinds, again.Kinds);
            Assert.Equal(rule.Each, again.Each);
            Assert.Equal(rule.Analyzer, again.Analyzer);
            Assert.Equal(rule.When is null, again.When is null);
        }
    }

    [Fact]
    public void Split_UnindentsEachItem_KeepingItsCommentsAndBlockText_NotTheNextRulesHeading()
    {
        var texts = InsightRuleText.Split("""
            rules:
              - id: one
                title: One # the first
                why: >-
                  folded
                  text
              # ---- the second ----
              - id: two
                title: Two
            """.ReplaceLineEndings("\r\n"));

        Assert.Equal(["id: one\ntitle: One # the first\nwhy: >-\n  folded\n  text\n", "id: two\ntitle: Two\n"], texts);
    }

    [Fact]
    public void Split_AFileOfOneRule_IsAllOfIt_AndNotAMapping_IsNull()
    {
        Assert.Equal(["# mine\nid: one\ntitle: One\n"], InsightRuleText.Split("# mine\nid: one\ntitle: One\n\n"));
        Assert.Null(InsightRuleText.Split("- a\n- b"));
        Assert.Null(InsightRuleText.Split("id: [unclosed"));
    }

    [Fact]
    public void AsCopy_ChangesTheIdAndMarksAPlainTitle()
    {
        Assert.Equal("id: one-copy\ntitle: One (copy)\nwhen:\n  id: inner\n",
            InsightRuleText.AsCopy("id: one\ntitle: One\nwhen:\n  id: inner\n", "one-copy"));

        // a quoted title is left alone rather than risk breaking it
        Assert.Equal("id: x\ntitle: \"One: two\"\n", InsightRuleText.AsCopy("id: one\ntitle: \"One: two\"\n", "x"));
        Assert.Null(InsightRuleText.AsCopy("{ id: one }", "x"));
    }

    [Fact]
    public void CopyId_And_NewFilePath_AvoidWhatsTaken()
    {
        Assert.Equal("a-copy-3", InsightRuleText.CopyId("a", id => id is "a-copy" or "a-copy-2"));

        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Assert.Equal(Path.Combine(folder, "a-b.yaml"), InsightRuleText.NewFilePath(folder, "a b"));
            File.WriteAllText(Path.Combine(folder, "a-b.yaml"), "");
            Assert.Equal(Path.Combine(folder, "a-b-2.yaml"), InsightRuleText.NewFilePath(folder, "a b"));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
