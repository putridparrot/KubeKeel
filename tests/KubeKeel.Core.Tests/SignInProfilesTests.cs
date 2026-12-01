using k8s.KubeConfigModels;
using KubeKeel.Clusters;
using KubeKeel.Helm;
using KubeKeel.Settings;

namespace KubeKeel.Core.Tests;

public class SignInProfilesTests
{
    private static ExternalExecution Exec(string command, params string[] args) =>
        new() { Command = command, Arguments = [.. args], ApiVersion = "client.authentication.k8s.io/v1" };

    [Theory]
    [InlineData("kubelogin", CloudSignIn.Azure)]
    [InlineData(@"C:\tools\kubelogin.exe", CloudSignIn.Azure)]
    [InlineData("az", CloudSignIn.Azure)]
    [InlineData("aws", CloudSignIn.Aws)]
    [InlineData("aws-iam-authenticator", CloudSignIn.Aws)]
    [InlineData("gke-gcloud-auth-plugin", CloudSignIn.Google)]
    [InlineData("doctl", CloudSignIn.None)]
    public void Kind_FollowsThePluginsCommand(string command, CloudSignIn expected) =>
        Assert.Equal(expected, SignInProfiles.Kind(Exec(command)));

    [Fact]
    public void Kind_IsNoneWithoutAPlugin() => Assert.Equal(CloudSignIn.None, SignInProfiles.Kind(null));

    [Theory]
    [InlineData(new[] { "get-token", "--login", "azurecli", "--server-id", "x" }, "azurecli")]
    [InlineData(new[] { "get-token", "-l", "interactive" }, "interactive")]
    [InlineData(new[] { "get-token", "--login=workloadidentity" }, "workloadidentity")]
    [InlineData(new[] { "get-token", "--server-id", "x" }, "devicecode")]
    public void KubeloginMode_IsReadFromItsArguments(string[] args, string expected) =>
        Assert.Equal(expected, SignInProfiles.KubeloginMode(Exec("kubelogin", args)));

    [Fact]
    public void KubeloginMode_IsNullForOtherPlugins() => Assert.Null(SignInProfiles.KubeloginMode(Exec("aws", "eks", "get-token")));

    [Theory]
    [InlineData("prod", true)]
    [InlineData("stg-prod_2.x", true)]
    [InlineData("", false)]
    [InlineData("..", false)]
    [InlineData("a b", false)]
    [InlineData("../prod", false)]
    [InlineData("prod; rm -rf ~", false)]
    public void Problem_AllowsOnlySafeNames(string profile, bool ok) => Assert.Equal(ok, SignInProfiles.Problem(profile) is null);

    [Fact]
    public void Environment_PicksEachCliConfiguration()
    {
        var folder = Path.Combine("home", "sign-in");

        Assert.Equal(Path.Combine(folder, "prod", "azure"), SignInProfiles.Environment(CloudSignIn.Azure, "prod", folder)["AZURE_CONFIG_DIR"]);
        Assert.Equal("prod", SignInProfiles.Environment(CloudSignIn.Aws, "prod", folder)["AWS_PROFILE"]);
        Assert.Equal(Path.Combine(folder, "prod", "gcloud"), SignInProfiles.Environment(CloudSignIn.Google, "prod", folder)["CLOUDSDK_CONFIG"]);
        Assert.Empty(SignInProfiles.Environment(CloudSignIn.None, "prod", folder));
    }

    [Fact]
    public void WithEnvironment_ChangesACopy_AndOverridesTheSameVariable()
    {
        var exec = Exec("kubelogin", "get-token");
        exec.EnvironmentVariables = [new Dictionary<string, string> { ["name"] = "AZURE_CONFIG_DIR", ["value"] = "old" },
                                     new Dictionary<string, string> { ["name"] = "OTHER", ["value"] = "kept" }];
        var configuration = new K8SConfiguration
        {
            Users = [new User { Name = "aks-user", UserCredentials = new UserCredentials { ExternalExecution = exec } },
                     new User { Name = "other", UserCredentials = new UserCredentials { Token = "t" } }],
            Contexts = [],
            Clusters = []
        };

        var copy = SignInProfiles.WithEnvironment(configuration, "aks-user", new Dictionary<string, string> { ["AZURE_CONFIG_DIR"] = "new" });

        var variables = copy.Users.Single(u => u.Name == "aks-user").UserCredentials.ExternalExecution.EnvironmentVariables
            .ToDictionary(v => v["name"], v => v["value"]);
        Assert.Equal(new Dictionary<string, string> { ["OTHER"] = "kept", ["AZURE_CONFIG_DIR"] = "new" }, variables);
        Assert.Equal("old", exec.EnvironmentVariables.First()["value"]); // the shared original is untouched
        Assert.Same(configuration.Users.Last(), copy.Users.Last());
    }

    [Fact]
    public void ClusterManager_GivesAContextItsProfilesVariables()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", """
            apiVersion: v1
            kind: Config
            clusters:
            - name: aks
              cluster:
                server: https://127.0.0.1:1
            contexts:
            - name: prod
              context:
                cluster: aks
                user: aks-user
            - name: local
              context:
                cluster: aks
                user: token-user
            users:
            - name: aks-user
              user:
                exec:
                  apiVersion: client.authentication.k8s.io/v1beta1
                  command: kubelogin
                  args: [get-token, --login, azurecli, --server-id, x]
            - name: token-user
              user:
                token: t
            """);
        var folder = Path.Combine(temp.Directory, "sign-in");
        using var manager = new ClusterManager([path], signInProfile: c => c is "prod" or "local" ? "stg-prod" : null, signInFolder: folder);

        Assert.Equal(CloudSignIn.Azure, manager.SignInKind("prod"));
        Assert.Equal(Path.Combine(folder, "stg-prod", "azure"), manager.SignInEnvironment("prod")["AZURE_CONFIG_DIR"]);
        Assert.Equal(CloudSignIn.None, manager.SignInKind("local"));
        Assert.Empty(manager.SignInEnvironment("local")); // no plugin: nothing to point anywhere
    }

    [Fact]
    public void ClusterManager_IgnoresANameThatIsNotSafe()
    {
        using var temp = new TempKubeConfig();
        var path = temp.Write("config", TempKubeConfig.SingleContext("dev", "c", "u").Replace("    token: token", "    exec:\n      command: aws\n      args: [eks, get-token]"));
        using var manager = new ClusterManager([path], signInProfile: _ => "x; whoami");

        Assert.Equal(CloudSignIn.Aws, manager.SignInKind("dev"));
        Assert.Empty(manager.SignInEnvironment("dev"));
    }

    [Fact]
    public async Task Helm_RunsWithTheContextsProfile()
    {
        HelmInvocation? seen = null;
        var cli = new HelmCli(() => ["/k/config"], (invocation, _) =>
        {
            seen = invocation;
            return Task.FromResult((0, "", ""));
        }, context => context == "prod" ? new Dictionary<string, string> { ["AZURE_CONFIG_DIR"] = "/p" } : new Dictionary<string, string>());

        await cli.RunAsync(["--kube-context=prod", "list"]);
        Assert.Equal("/p", seen!.Environment["AZURE_CONFIG_DIR"]);
        Assert.Equal("/k/config", seen.Environment["KUBECONFIG"]);

        await cli.RunAsync(["--kube-context=dev", "list"]);
        Assert.False(seen.Environment.ContainsKey("AZURE_CONFIG_DIR"));
    }

    [Fact]
    public void Terminal_GetsKubeconfigAndTheProfile()
    {
        var environment = TerminalKubeconfig.Environment("/sel.yaml", ["/k/config"], new Dictionary<string, string> { ["AWS_PROFILE"] = "prod" });

        Assert.Equal("prod", environment["AWS_PROFILE"]);
        Assert.StartsWith("/sel.yaml", environment["KUBECONFIG"]);
    }

    [Fact]
    public async Task AFailedSignIn_WithAProfile_SaysToSignInToThatProfile()
    {
        var exec = Exec("dotnet", "no-such-dotnet-command-kubekeel");
        exec.EnvironmentVariables = [new Dictionary<string, string> { ["name"] = "AZURE_CONFIG_DIR", ["value"] = "/p/azure" }];

        var e = await CredentialPlugins.ExplainAsync("prod", exec, new k8s.Exceptions.KubeConfigException("failed"));

        Assert.Contains("AZURE_CONFIG_DIR=/p/azure", e.Message);
        Assert.Contains("Sign-in button", e.Message);
    }

    [Fact]
    public void Profiles_FollowARenamedContext_AndGoWithARemovedOne()
    {
        var settings = new AppSettings { SignInProfiles = new Dictionary<string, string> { ["dev"] = "a", ["prod"] = "b" } };

        Assert.Equal("a", ClusterCatalog.Moved(settings, "dev", "staging").SignInProfiles["staging"]);
        Assert.False(ClusterCatalog.Forgotten(settings, "dev").SignInProfiles.ContainsKey("dev"));
        Assert.Equal("b", ClusterCatalog.Forgotten(settings, "dev").SignInProfiles["prod"]);
    }

    // a kubeconfig written on Windows is read on Linux and macOS too: \ counts as a separator on every OS
    [Theory]
    [InlineData("kubelogin", "kubelogin")]
    [InlineData(@"C:\tools\kubelogin.exe", "kubelogin")]
    [InlineData("/usr/local/bin/kubelogin", "kubelogin")]
    [InlineData(@"""C:\Program Files\Amazon\AWSCLIV2\aws.exe""", "aws")]
    [InlineData("gke-gcloud-auth-plugin", "gke-gcloud-auth-plugin")]
    [InlineData(null, "")]
    public void ToolName_IsTheProgramName_WhicheverSeparators(string? command, string expected) =>
        Assert.Equal(expected, CredentialPlugins.ToolName(command));
}
