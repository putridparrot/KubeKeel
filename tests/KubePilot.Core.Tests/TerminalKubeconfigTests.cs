using KubePilot.Clusters;
using YamlDotNet.RepresentationModel;

namespace KubePilot.Core.Tests;

public class TerminalKubeconfigTests
{
    private static readonly KubeContext Aks = new("arn:aws:eks:eu-west-1:123:cluster/prod", "prod-cluster", "https://x", "admin@prod", "default", "/home/me/.kube/config");

    [Fact]
    public void Content_SelectsTheContextAndNamespace_WithoutCredentials()
    {
        var yaml = TerminalKubeconfig.Content(Aks, "contract");

        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        var root = (YamlMappingNode)stream.Documents[0].RootNode;
        var context = (YamlMappingNode)((YamlMappingNode)((YamlSequenceNode)root["contexts"])[0])["context"];

        Assert.Equal("arn:aws:eks:eu-west-1:123:cluster/prod", root["current-context"].ToString()); // ':' and '/' survive quoting
        Assert.Equal(("prod-cluster", "admin@prod", "contract"), (context["cluster"].ToString(), context["user"].ToString(), context["namespace"].ToString()));
        Assert.False(root.Children.ContainsKey("users"));    // no credentials
        Assert.False(root.Children.ContainsKey("clusters"));
    }

    [Fact]
    public void Content_NoNamespaceChosen_KeepsTheContextsOwn()
    {
        Assert.Contains("namespace: \"default\"", TerminalKubeconfig.Content(Aks, null));
    }

    [Fact]
    public void Write_UsesASafeFileName_AndKubeconfigListsItFirst()
    {
        var folder = Path.Combine(Path.GetTempPath(), "kubepilot-tests", Guid.NewGuid().ToString("N"));

        var path = TerminalKubeconfig.Write(folder, Aks, "contract");

        Assert.Equal("arn_aws_eks_eu-west-1_123_cluster_prod.yaml", Path.GetFileName(path));
        Assert.Equal($"{path}{Path.PathSeparator}/home/me/.kube/config", TerminalKubeconfig.KubeconfigVariable(path, ["/home/me/.kube/config"]));
    }
}
