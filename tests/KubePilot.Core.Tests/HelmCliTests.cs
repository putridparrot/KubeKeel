using System.ComponentModel;
using KubePilot.Helm;

namespace KubePilot.Core.Tests;

public class HelmCliTests
{
    private static readonly HelmRelease Release = new("web", "shop", 3, "deployed", "web", "1.2.0", "2.0", null, null, null, null, "", "", "Secret", "sh.helm.release.v1.web.v3");

    [Fact]
    public void Rollback_TargetsTheContextNamespaceAndRevision()
    {
        Assert.Equal(["--kube-context=dev", "--namespace", "shop", "rollback", "web", "2"], HelmCli.RollbackArgs("dev", Release, 2, dryRun: false));
        Assert.Equal("helm --namespace shop uninstall web --dry-run", HelmCli.Display(HelmCli.UninstallArgs("dev", Release, dryRun: true)));
    }

    [Fact]
    public async Task Run_PassesKubeconfigAndReportsSuccess()
    {
        HelmInvocation? seen = null;
        var cli = new HelmCli(["/home/me/.kube/config", "/home/me/.kube/extra"], (invocation, _) =>
        {
            seen = invocation;
            return Task.FromResult((0, "Rollback was a success! Happy Helming!\n", ""));
        });

        var result = await cli.RollbackAsync("dev", Release, 2, dryRun: false);

        Assert.True(result.Success);
        Assert.Equal("Rollback was a success! Happy Helming!", result.Output);
        Assert.Equal("helm", seen!.FileName);
        Assert.Equal($"/home/me/.kube/config{Path.PathSeparator}/home/me/.kube/extra", seen.Environment["KUBECONFIG"]);
    }

    [Fact]
    public async Task Run_Failure_CarriesHelmsMessage()
    {
        var cli = new HelmCli([], (_, _) => Task.FromResult((1, "", "Error: release: not found\n")));

        var result = await cli.UninstallAsync("dev", Release, dryRun: false);

        Assert.Equal((false, "Error: release: not found", false), (result.Success, result.Error, result.NotInstalled));
    }

    [Fact]
    public async Task Run_HelmMissing_SaysHowToInstallIt()
    {
        var cli = new HelmCli([], (_, _) => throw new Win32Exception(2, "The system cannot find the file specified"));

        var result = await cli.RollbackAsync("dev", Release, 2, dryRun: true);

        Assert.True(result.NotInstalled);
        Assert.Contains("winget install Helm.Helm", result.Error);
    }
}
