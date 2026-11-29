using System.Net;
using k8s.KubeConfigModels;
using KubeKeel.Clusters;

namespace KubeKeel.Core.Tests;

/// <summary>
/// The sign-in explanations, with stand-in plugins that run anywhere: "dotnet" (which exists wherever the tests
/// run) failing or printing something that isn't a credential, and a command that doesn't exist.
/// </summary>
public class CredentialPluginsTests
{
    private static ExternalExecution Exec(string command, params string[] args) =>
        new() { Command = command, Arguments = [.. args], ApiVersion = "client.authentication.k8s.io/v1" };

    private static readonly Exception Original = new k8s.Exceptions.KubeConfigException("external exec failed due to failed deserialization process");

    [Fact]
    public async Task AMissingPlugin_SaysWhatToInstall()
    {
        var e = await CredentialPlugins.ExplainAsync("aks-prod", Exec("kubelogin-that-is-not-installed", "get-token"), Original);

        Assert.Equal(HttpStatusCode.Unauthorized, e.StatusCode);
        Assert.Contains("needs \"kubelogin-that-is-not-installed\", which isn't installed", e.Message);
    }

    [Fact]
    public async Task AFailingPlugin_SaysWhatItSaid()
    {
        var e = await CredentialPlugins.ExplainAsync("aks-prod", Exec("dotnet", "no-such-dotnet-command-kubekeel"), Original);

        Assert.StartsWith("Signing in to aks-prod failed: \"dotnet\" said:", e.Message);
        Assert.DoesNotContain("deserialization", e.Message);
    }

    [Fact]
    public async Task APluginPrintingSomethingElse_IsCalledOut()
    {
        var e = await CredentialPlugins.ExplainAsync("eks", Exec("dotnet", "--version"), Original);

        Assert.Contains("didn't return a credential KubeKeel could read", e.Message);
    }

    [Theory]
    [InlineData("kubelogin", "AADSTS70043: The refresh token has expired", "az login")]
    [InlineData("aws", "Error when retrieving token from sso: Token has expired and refresh failed. Run aws sso login", "aws sso login")]
    [InlineData("gke-gcloud-auth-plugin", "Reauthentication required. Please run gcloud auth login", "gcloud auth login")]
    [InlineData("kubelogin", "something else", "run kubectl once")]
    [InlineData("custom-thing", "something else", "")]
    public void SignInHints_FollowWhatThePluginSaid(string command, string error, string expected)
    {
        var hint = CredentialPlugins.SignInHint(command, error);

        if (expected.Length == 0)
        {
            Assert.Empty(hint);
        }
        else
        {
            Assert.Contains(expected, hint);
        }
    }

    [Theory]
    [InlineData("kubelogin", "az aks install-cli")]
    [InlineData("C:/tools/kubelogin.exe", "az aks install-cli")]
    [InlineData("aws", "AWS CLI")]
    [InlineData("gke-gcloud-auth-plugin", "gcloud components install")]
    public void InstallHints_ForTheUsualPlugins(string command, string expected) =>
        Assert.Contains(expected, CredentialPlugins.InstallHint(command));

    [Fact]
    public void ThePlugin_IsFoundFromTheContextsUser()
    {
        var config = new K8SConfiguration
        {
            Users = [new User { Name = "aks-user", UserCredentials = new UserCredentials { ExternalExecution = Exec("kubelogin", "get-token") } }]
        };

        Assert.Equal("kubelogin", CredentialPlugins.For(config, "aks-user")?.Command);
        Assert.Null(CredentialPlugins.For(config, "someone-else"));
    }
}
