using KubeKeel.Clusters;

namespace KubeKeel.Core.Tests;

/// <summary>A cloud account's clusters, with a stand-in for the CLIs that records what it was asked to run.</summary>
public class CloudClustersTests : IDisposable
{
    private readonly TempKubeConfig _temp = new();
    private readonly List<CliInvocation> _runs = [];
    private readonly List<string> _filesSeen = [];

    public void Dispose() => _temp.Dispose();

    private string SignInFolder => Path.Combine(_temp.Directory, "sign-in");
    private string TempFolder => Path.Combine(_temp.Directory, "tmp");

    private CloudClusters Create(Func<CliInvocation, CliResult> answer) =>
        new(SignInFolder, TempFolder, (invocation, _) =>
        {
            _runs.Add(invocation);
            return Task.FromResult(answer(invocation));
        });

    private static CliResult Ok(string output = "") => new(0, output, "");

    // where a get-credentials command was told to write
    private static string? TargetFile(CliInvocation run)
    {
        var args = run.Arguments.ToList();
        foreach (var flag in new[] { "--file", "--kubeconfig" })
        {
            var i = args.IndexOf(flag);
            if (i >= 0 && i + 1 < args.Count)
            {
                return args[i + 1];
            }
        }

        return run.Environment.GetValueOrDefault("KUBECONFIG");
    }

    [Fact]
    public async Task Azure_ListsSubscriptions_DefaultFirst()
    {
        var cloud = Create(_ => Ok("""[{"id":"b","name":"Beta","isDefault":false},{"id":"a","name":"Alpha","isDefault":true}]"""));

        var accounts = await cloud.AccountsAsync(CloudSignIn.Azure, null);

        Assert.Equal(["a", "b"], accounts.Select(a => a.Id));
        Assert.True(accounts[0].IsDefault);
        Assert.Equal(["account", "list", "--output", "json"], _runs.Single().Arguments);
    }

    [Fact]
    public async Task Azure_ListsClusters_WithTheProfilesConfiguration()
    {
        var cloud = Create(_ => Ok("""[{"name":"aks-prod","resourceGroup":"rg-prod","location":"uksouth"}]"""));

        var clusters = await cloud.ListAsync(CloudSignIn.Azure, "stg-prod", "sub-1");

        var cluster = Assert.Single(clusters);
        Assert.Equal(("aks-prod", "rg-prod", "uksouth", "sub-1"), (cluster.Name, cluster.Group, cluster.Location, cluster.Account));
        Assert.Equal(Path.Combine(SignInFolder, "stg-prod", "azure"), _runs.Single().Environment["AZURE_CONFIG_DIR"]);
        Assert.Contains("sub-1", _runs.Single().Arguments);
    }

    [Fact]
    public async Task Azure_Kubeconfig_IsFetched_SwitchedToAzureCliSignIn_AndTheFileRemoved()
    {
        var cloud = Create(run =>
        {
            if (run.Program == "az")
            {
                var file = TargetFile(run)!;
                _filesSeen.Add(file);
                File.WriteAllText(file, TempKubeConfig.SingleContext("aks-prod", "aks-prod", "clusterUser").Replace("    token: token", "    exec:\n      command: kubelogin\n      args: [get-token, --login, devicecode]"));
            }
            else if (run.Program == "kubelogin")
            {
                var file = TargetFile(run)!;
                File.WriteAllText(file, File.ReadAllText(file).Replace("devicecode", "azurecli"));
            }

            return Ok();
        });

        var yaml = await cloud.KubeconfigAsync([new CloudCluster(CloudSignIn.Azure, "aks-prod", "rg-prod", "uksouth", "sub-1")], "stg-prod");

        Assert.Contains("azurecli", yaml);
        Assert.Equal(["az", "kubelogin"], _runs.Select(r => r.Program));
        Assert.Equal(["--login", "azurecli"], _runs[1].Arguments.Skip(1).Take(2));
        Assert.All(_runs, r => Assert.Equal(Path.Combine(SignInFolder, "stg-prod", "azure"), r.Environment["AZURE_CONFIG_DIR"]));
        Assert.False(File.Exists(_filesSeen.Single())); // it may hold credentials
        Assert.DoesNotContain("--admin", _runs[0].Arguments);
    }

    [Fact]
    public async Task Azure_Kubeconfig_SaysWhenKubeloginIsMissing()
    {
        var cloud = Create(run =>
        {
            if (run.Program == "kubelogin")
            {
                return new CliResult(-1, "", "", NotFound: true);
            }

            File.WriteAllText(TargetFile(run)!, "users:\n- user:\n    exec:\n      command: kubelogin\n");
            return Ok();
        });

        var e = await Assert.ThrowsAsync<CloudCliException>(() =>
            cloud.KubeconfigAsync([new CloudCluster(CloudSignIn.Azure, "aks", "rg", "uksouth", "sub")], null));

        Assert.Contains("needs kubelogin", e.Message);
    }

    [Fact]
    public async Task Aws_StartsFromTheConfiguredRegion_AndNamesTheContextAfterTheCluster()
    {
        var cloud = Create(run => run.Arguments[0] switch
        {
            "configure" => Ok("eu-west-1\n"),
            "eks" when run.Arguments[1] == "list-clusters" => Ok("""{"clusters":["shop","api"]}"""),
            _ => WriteAndOk(run)
        });

        Assert.Equal("eu-west-1", await cloud.DefaultScopeAsync(CloudSignIn.Aws, "prod"));
        var clusters = await cloud.ListAsync(CloudSignIn.Aws, "prod", "eu-west-1");
        Assert.Equal(["api", "shop"], clusters.Select(c => c.Name));

        await cloud.KubeconfigAsync([clusters[1]], "prod");

        var update = _runs.Last();
        Assert.Equal(["eks", "update-kubeconfig", "--name", "shop", "--region", "eu-west-1"], update.Arguments.Take(6));
        Assert.Equal("shop", update.Arguments[update.Arguments.ToList().IndexOf("--alias") + 1]);
        Assert.All(_runs, r => Assert.Equal("prod", r.Environment["AWS_PROFILE"]));
    }

    [Fact]
    public async Task Google_WritesWhereKubeconfigPoints()
    {
        var cloud = Create(run => run.Arguments[0] == "container" && run.Arguments[2] == "list"
            ? Ok("""[{"name":"gke-1","location":"europe-west2"}]""")
            : WriteAndOk(run));

        var clusters = await cloud.ListAsync(CloudSignIn.Google, null, "my-project");
        await cloud.KubeconfigAsync(clusters, null);

        var get = _runs.Last();
        Assert.Equal(["container", "clusters", "get-credentials", "gke-1", "--location", "europe-west2", "--project", "my-project"], get.Arguments.Take(8));
        Assert.StartsWith(TempFolder, get.Environment["KUBECONFIG"]);
    }

    [Fact]
    public async Task AMissingCli_SaysWhatToInstall()
    {
        var cloud = Create(_ => new CliResult(-1, "", "", NotFound: true));

        var e = await Assert.ThrowsAsync<CloudCliException>(() => cloud.AccountsAsync(CloudSignIn.Azure, null));

        Assert.Contains("\"az\" isn't installed", e.Message);
        Assert.Contains("winget install Microsoft.AzureCLI", e.Message);
    }

    [Fact]
    public async Task NotSignedIn_SaysToSignIn()
    {
        var cloud = Create(_ => new CliResult(1, "", "ERROR: Please run 'az login' to setup account."));

        var e = await Assert.ThrowsAsync<CloudCliException>(() => cloud.ListAsync(CloudSignIn.Azure, null, "sub"));

        Assert.Contains("Sign in first", e.Message);
    }

    [Theory]
    [InlineData("rg & calc")]
    [InlineData("name\"quoted")]
    [InlineData("a b")]
    public async Task NamesThatAShellCouldReadAsMore_AreRefused(string bad)
    {
        var cloud = Create(_ => Ok());

        await Assert.ThrowsAsync<CloudCliException>(() =>
            cloud.KubeconfigAsync([new CloudCluster(CloudSignIn.Azure, "aks", bad, "uksouth", "sub")], null));
        await Assert.ThrowsAsync<CloudCliException>(() => cloud.ListAsync(CloudSignIn.Aws, null, bad));
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task AnInvalidProfile_IsNotPassedOn()
    {
        var cloud = Create(_ => Ok("[]"));

        await cloud.AccountsAsync(CloudSignIn.Azure, "../elsewhere");

        Assert.Empty(_runs.Single().Environment);
    }

    private CliResult WriteAndOk(CliInvocation run)
    {
        File.WriteAllText(TargetFile(run)!, TempKubeConfig.SingleContext("ctx", "c", "u"));
        return Ok();
    }
}
