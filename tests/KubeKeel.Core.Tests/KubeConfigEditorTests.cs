using KubeKeel.Clusters;

namespace KubeKeel.Core.Tests;

public class KubeConfigEditorTests
{
    private static KubeConfigEditor Editor(TempKubeConfig temp) =>
        new(Path.Combine(temp.Directory, "kubeconfigs"), Path.Combine(temp.Directory, "backups"));

    private const string TwoContexts = """
        apiVersion: v1
        kind: Config
        current-context: a
        clusters:
        - name: shared
          cluster:
            server: https://127.0.0.1:1
            certificate-authority: certs/ca.crt
        contexts:
        - name: a
          context:
            cluster: shared
            user: alice
        - name: b
          context:
            cluster: shared
            user: bob
        users:
        - name: alice
          user:
            token: t1
        - name: bob
          user:
            token: t2
        preferences:
          colors: true
        """;

    [Fact]
    public void Parse_ListsContextsAndClashes()
    {
        var preview = KubeConfigEditor.Parse(TwoContexts, ["b", "other"]);

        Assert.True(preview.CanAdd);
        Assert.Equal(["a", "b"], preview.Contexts);
        Assert.Equal(["b"], preview.Clashes);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("not: [valid", "can be read")]
    [InlineData("apiVersion: v1\nkind: Config\nclusters: []\ncontexts: []\nusers: []\n", "no contexts")]
    public void Parse_ExplainsWhatIsWrong(string yaml, string expected)
    {
        var preview = KubeConfigEditor.Parse(yaml, []);

        Assert.False(preview.CanAdd);
        Assert.Contains(preview.Problems, p => p.Contains(expected, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Parse_FlagsAContextWhoseClusterIsMissing()
    {
        var yaml = TempKubeConfig.SingleContext("dev", "c", "u").Replace("cluster: c", "cluster: missing");

        var preview = KubeConfigEditor.Parse(yaml, []);

        Assert.Contains(preview.Problems, p => p.Contains("dev") && p.Contains("cluster"));
    }

    [Fact]
    public void Add_WritesItsOwnFile_RenamingClashesAndKeepingUnknownFields()
    {
        using var temp = new TempKubeConfig();
        var editor = Editor(temp);

        var file = editor.Add(TwoContexts, new Dictionary<string, string> { ["a"] = "a-2" },
            existingClusters: ["shared"], existingUsers: ["nobody"], sourceDirectory: Path.Combine(temp.Directory, "src"));

        Assert.Equal(editor.Folder, Path.GetDirectoryName(file));
        var load = KubeConfigLoader.Load([file]);
        Assert.Empty(load.Errors);
        Assert.Equal(["a-2", "b"], load.Contexts.Select(c => c.Name).OrderBy(n => n));
        Assert.All(load.Contexts, c => Assert.Equal("shared-kubekeel", c.ClusterName)); // its cluster got a free name
        Assert.Equal("a-2", load.Configuration.CurrentContext);

        var text = File.ReadAllText(file);
        Assert.Contains("colors: true", text);
        Assert.Contains(Path.Combine(temp.Directory, "src", "certs", "ca.crt"), text); // relative path pinned down
        Assert.DoesNotContain("...", text);
    }

    [Fact]
    public void Add_TwiceGivesTwoFiles()
    {
        using var temp = new TempKubeConfig();
        var editor = Editor(temp);
        var yaml = TempKubeConfig.SingleContext("dev", "c", "u");

        var first = editor.Add(yaml);
        var second = editor.Add(yaml, new Dictionary<string, string> { ["dev"] = "dev-2" });

        Assert.NotEqual(first, second);
        Assert.Equal(2, Directory.GetFiles(editor.Folder, "*.yaml").Length);
    }

    [Fact]
    public void Rename_ChangesTheContextAndBacksUpFirst()
    {
        using var temp = new TempKubeConfig();
        var editor = Editor(temp);
        var file = editor.Add(TwoContexts);

        var backup = editor.Rename(file, "a", "alpha");

        var load = KubeConfigLoader.Load([file]);
        Assert.Equal(["alpha", "b"], load.Contexts.Select(c => c.Name).OrderBy(n => n));
        Assert.Equal("alpha", load.Configuration.CurrentContext);
        Assert.Contains("name: a\n", File.ReadAllText(backup).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Remove_KeepsWhatOtherContextsUse_AndRestoreUndoesIt()
    {
        using var temp = new TempKubeConfig();
        var editor = Editor(temp);
        var file = editor.Add(TwoContexts);

        var backup = editor.Remove(file, "a");

        var load = KubeConfigLoader.Load([file]);
        var b = Assert.Single(load.Contexts);
        Assert.Equal("b", b.Name);
        Assert.Contains(load.Configuration.Clusters, c => c.Name == "shared"); // still used by b
        Assert.DoesNotContain(load.Configuration.Users, u => u.Name == "alice");
        Assert.Null(load.Configuration.CurrentContext);

        editor.Restore(backup, file);
        Assert.Equal(2, KubeConfigLoader.Load([file]).Contexts.Count);
    }

    [Fact]
    public void Remove_TheLastContextDeletesTheFile()
    {
        using var temp = new TempKubeConfig();
        var editor = Editor(temp);
        var file = editor.Add(TempKubeConfig.SingleContext("dev", "c", "u"));

        var backup = editor.Remove(file, "dev");

        Assert.False(File.Exists(file));
        editor.Restore(backup, file);
        Assert.Equal("dev", Assert.Single(KubeConfigLoader.Load([file]).Contexts).Name);
    }

    [Fact]
    public void RefusesFilesOutsideItsFolder()
    {
        using var temp = new TempKubeConfig();
        var editor = Editor(temp);
        var users = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u"));
        var before = File.ReadAllText(users);

        Assert.Throws<InvalidOperationException>(() => editor.Rename(users, "dev", "x"));
        Assert.Throws<InvalidOperationException>(() => editor.Remove(users, "dev"));
        Assert.Equal(before, File.ReadAllText(users));
    }

    [Fact]
    public void KeepsOnlyTheLatestBackups()
    {
        using var temp = new TempKubeConfig();
        var editor = Editor(temp);
        var file = editor.Add(TempKubeConfig.SingleContext("dev", "c", "u"));

        for (var i = 0; i < KubeConfigEditor.MaxBackups + 5; i++)
        {
            editor.Rename(file, i % 2 == 0 ? "dev" : "dev2", i % 2 == 0 ? "dev2" : "dev");
        }

        Assert.Equal(KubeConfigEditor.MaxBackups, Directory.GetFiles(editor.BackupFolder, "*.yaml").Length);
    }

    [Theory]
    [InlineData("arn:aws:eks:eu-west-1:123:cluster/prod", "arn-aws-eks-eu-west-1-123-cluster-prod")]
    [InlineData("kind-dev", "kind-dev")]
    [InlineData("  ", "cluster")]
    public void SafeFileName(string name, string expected) => Assert.Equal(expected, KubeConfigEditor.SafeFileName(name));
}
