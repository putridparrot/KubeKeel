using KubePilot.Clusters;

namespace KubePilot.Core.Tests;

public class KubeConfigLoaderTests
{
    [Fact]
    public void Load_SingleFile_FlattensContexts()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", TempKubeConfig.SingleContext("dev", "dev-cluster", "dev-user", "https://dev:6443", ns: "apps"));

        var result = KubeConfigLoader.Load([path]);

        Assert.Empty(result.Errors);
        Assert.Equal([path], result.Files);
        Assert.Equal("dev", result.Configuration.CurrentContext);
        var context = Assert.Single(result.Contexts);
        Assert.Equal(new KubeContext("dev", "dev-cluster", "https://dev:6443", "dev-user", "apps", path), context);
    }

    [Fact]
    public void Load_ContextWithoutNamespace_HasNullNamespace()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u"));

        var context = Assert.Single(KubeConfigLoader.Load([path]).Contexts);

        Assert.Null(context.Namespace);
    }

    [Fact]
    public void Load_MultipleFiles_MergesWithFirstDefinitionWinning()
    {
        using var temp = new TempKubeConfig();
        var first = temp.Write("a", TempKubeConfig.SingleContext("shared", "shared-cluster", "u1", "https://first:6443", setCurrent: false));
        var second = temp.Write("b", $"""
            apiVersion: v1
            kind: Config
            current-context: other
            clusters:
            - name: shared-cluster
              cluster: {"{"} server: "https://second:6443" {"}"}
            - name: other-cluster
              cluster: {"{"} server: "https://other:6443" {"}"}
            contexts:
            - name: shared
              context: {"{"} cluster: other-cluster, user: u2 {"}"}
            - name: other
              context: {"{"} cluster: other-cluster, user: u2 {"}"}
            users:
            - name: u2
              user: {"{"} token: t {"}"}
            """);

        var result = KubeConfigLoader.Load([first, second]);

        Assert.Equal(["shared", "other"], result.Contexts.Select(c => c.Name));

        // "shared" and "shared-cluster" come from the first file, so it keeps the first server
        var shared = result.Contexts.Single(c => c.Name == "shared");
        Assert.Equal("https://first:6443", shared.Server);
        Assert.Equal(first, shared.SourceFile);

        var other = result.Contexts.Single(c => c.Name == "other");
        Assert.Equal("https://other:6443", other.Server);
        Assert.Equal(second, other.SourceFile);

        // the first file doesn't set current-context, so the second file's applies
        Assert.Equal("other", result.Configuration.CurrentContext);
    }

    [Fact]
    public void Load_CurrentContext_ComesFromFirstFileThatSetsIt()
    {
        using var temp = new TempKubeConfig();
        var first = temp.Write("a", TempKubeConfig.SingleContext("one", "c1", "u1"));
        var second = temp.Write("b", TempKubeConfig.SingleContext("two", "c2", "u2"));

        var result = KubeConfigLoader.Load([first, second]);

        Assert.Equal("one", result.Configuration.CurrentContext);
    }

    [Fact]
    public void Load_MissingFiles_AreIgnored()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u"));

        var result = KubeConfigLoader.Load([Path.Combine(temp.Directory, "does-not-exist"), path]);

        Assert.Empty(result.Errors);
        Assert.Equal([path], result.Files);
        Assert.Single(result.Contexts);
    }

    [Fact]
    public void Load_NoFiles_ReturnsEmptyConfiguration()
    {
        var result = KubeConfigLoader.Load([]);

        Assert.Empty(result.Contexts);
        Assert.Empty(result.Files);
        Assert.Null(result.Configuration.CurrentContext);
    }

    [Fact]
    public void Load_MalformedFile_IsReportedAndOtherFilesStillLoad()
    {
        using var temp = new TempKubeConfig();
        var bad = temp.Write("bad", "this: is: not: [valid yaml");
        var good = temp.Write("good", TempKubeConfig.SingleContext("dev", "c", "u"));

        var result = KubeConfigLoader.Load([bad, good]);

        var error = Assert.Single(result.Errors);
        Assert.Equal(bad, error.File);
        Assert.Equal([good], result.Files);
        Assert.Single(result.Contexts);
    }

    [Fact]
    public void Load_RelativeCertificatePaths_ResolveAgainstTheirOwnFile()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write(Path.Combine("nested", "config"), """
            apiVersion: v1
            kind: Config
            clusters:
            - name: c
              cluster:
                server: https://c:6443
                certificate-authority: certs/ca.crt
            contexts:
            - name: dev
              context: { cluster: c, user: u }
            users:
            - name: u
              user:
                client-certificate: certs/client.crt
                client-key: /absolute/client.key
            """);
        var nested = Path.Combine(temp.Directory, "nested");

        var config = KubeConfigLoader.Load([path]).Configuration;

        Assert.Equal(Path.Combine(nested, "certs", "ca.crt"), config.Clusters.Single().ClusterEndpoint.CertificateAuthority);
        var credentials = config.Users.Single().UserCredentials;
        Assert.Equal(Path.Combine(nested, "certs", "client.crt"), credentials.ClientCertificate);
        Assert.Equal("/absolute/client.key", credentials.ClientKey);
    }

    [Fact]
    public void Load_DuplicatePaths_AreLoadedOnce()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u"));

        var result = KubeConfigLoader.Load([path, path]);

        Assert.Equal([path], result.Files);
        Assert.Single(result.Contexts);
    }
}
