using KubeKeel.Helm;

namespace KubeKeel.Core.Tests;

public class HelmChartsTests : IDisposable
{
    private readonly TempKubeConfig _temp = new();
    private readonly List<HelmInvocation> _runs = [];
    private readonly List<string?> _valuesSeen = [];

    public void Dispose() => _temp.Dispose();

    private HelmCharts Create(Func<HelmInvocation, (int, string, string)> answer) =>
        new(new HelmCli(["/k/config"], (invocation, _) =>
        {
            _runs.Add(invocation);
            var args = invocation.Arguments.ToList();
            var f = args.IndexOf("-f");
            _valuesSeen.Add(f >= 0 && File.Exists(args[f + 1]) ? File.ReadAllText(args[f + 1]) : null);
            return Task.FromResult(answer(invocation));
        }), Path.Combine(_temp.Directory, "tmp"));

    [Fact]
    public async Task Repos_AreHelmsOwn_AndNoneIsEmpty()
    {
        var charts = Create(_ => (0, """[{"name":"bitnami","url":"https://charts.bitnami.com/bitnami"}]""", ""));
        Assert.Equal([new HelmRepo("bitnami", "https://charts.bitnami.com/bitnami")], await charts.ReposAsync());

        var none = Create(_ => (1, "", "Error: no repositories to show"));
        Assert.Empty(await none.ReposAsync());
    }

    [Theory]
    [InlineData("bitnami", "https://charts.bitnami.com/bitnami", true)]
    [InlineData("my repo", "https://x", false)]
    [InlineData("--set", "https://x", false)]
    [InlineData("good", "file:///etc", false)]
    [InlineData("good", "https://x y", false)]
    public void RepoAdd_TakesANameAndAnHttpUrlOnly(string name, string url, bool ok)
    {
        if (ok)
        {
            Assert.Equal(["repo", "add", name, url, "--force-update"], HelmCharts.RepoAddArgs(name, url));
        }
        else
        {
            Assert.Throws<HelmArgumentException>(() => HelmCharts.RepoAddArgs(name, url));
        }
    }

    [Fact]
    public async Task Versions_AreOfThatChartOnly()
    {
        var charts = Create(_ => (0, """
            [{"name":"ingress-nginx/ingress-nginx","version":"4.15.1","app_version":"1.15.1","description":"d"},
             {"name":"ingress-nginx/ingress-nginx","version":"4.15.0","app_version":"1.15.0","description":"d"},
             {"name":"ingress-nginx/ingress-nginx-extra","version":"1.0.0","app_version":"","description":"d"}]
            """, ""));

        var versions = await charts.VersionsAsync("ingress-nginx/ingress-nginx");

        Assert.Equal(["4.15.1", "4.15.0"], versions.Select(v => v.Version));
        Assert.Equal(["search", "repo", "ingress-nginx/ingress-nginx", "--versions", "--output", "json"], _runs.Single().Arguments);
    }

    [Fact]
    public async Task Find_MatchesAReleasesChartByItsName_InAnyRepo()
    {
        var charts = Create(_ => (0, """
            [{"name":"bitnami/nginx","version":"18.1.0","app_version":"1.27","description":"d"},
             {"name":"other/nginx","version":"1.0.0","app_version":"1.25","description":"d"},
             {"name":"bitnami/nginx-ingress-controller","version":"11.0.0","app_version":"1.11","description":"d"}]
            """, ""));

        var found = await charts.FindAsync("nginx");

        Assert.Equal(["bitnami/nginx", "other/nginx"], found.Select(c => c.Name));
        Assert.Equal("nginx", found[0].ShortName);
        Assert.Equal("bitnami", found[0].Repo);
    }

    [Fact]
    public void Install_CreatesTheNamespace_AndUpgrade_DoesNotReuseValues()
    {
        Assert.Equal(["--kube-context=dev", "--namespace", "web", "install", "shop", "bitnami/nginx", "--version", "18.1.0", "--create-namespace", "-f", "v.yaml"],
            HelmCharts.InstallArgs("dev", "shop", "web", "bitnami/nginx", "18.1.0", "v.yaml", dryRun: false));

        var upgrade = HelmCharts.UpgradeArgs("dev", "shop", "web", "bitnami/nginx", "18.2.0", null, dryRun: true);
        Assert.Equal(["--kube-context=dev", "--namespace", "web", "upgrade", "shop", "bitnami/nginx", "--version", "18.2.0", "--dry-run"], upgrade);
        Assert.DoesNotContain("--reuse-values", upgrade);
    }

    [Theory]
    [InlineData("Shop", "web", "bitnami/nginx", "1.0.0")]
    [InlineData("shop", "web;rm", "bitnami/nginx", "1.0.0")]
    [InlineData("shop", "web", "nginx", "1.0.0")]
    [InlineData("shop", "web", "bitnami/nginx", "--set=x")]
    [InlineData("-shop", "web", "bitnami/nginx", "1.0.0")]
    public void Install_RefusesWhatIsNotANameOrVersion(string release, string ns, string chart, string version) =>
        Assert.Throws<HelmArgumentException>(() => HelmCharts.InstallArgs("dev", release, ns, chart, version, null, false));

    [Fact]
    public async Task Values_GoInAFileForTheRun_ThatIsDeletedAfter()
    {
        var charts = Create(_ => (0, "Release \"shop\" has been upgraded.", ""));
        string? file = null;

        var result = await charts.RunWithValuesAsync(f =>
        {
            file = f;
            return HelmCharts.UpgradeArgs("dev", "shop", "web", "bitnami/nginx", "18.2.0", f, false);
        }, "replicaCount: 3\npassword: secret\n");

        Assert.True(result.Success);
        Assert.Equal("replicaCount: 3\npassword: secret\n", _valuesSeen.Single());
        Assert.False(File.Exists(file)); // values often hold passwords
        Assert.Equal("helm --namespace web upgrade shop bitnami/nginx --version 18.2.0 -f values.yaml",
            HelmCharts.Display(HelmCharts.UpgradeArgs("dev", "shop", "web", "bitnami/nginx", "18.2.0", file, false), file));
    }

    [Fact]
    public async Task NoValues_NoFile()
    {
        var charts = Create(_ => (0, "", ""));

        await charts.RunWithValuesAsync(f => HelmCharts.InstallArgs("dev", "shop", "web", "bitnami/nginx", "1.0.0", f, true), "  ");

        Assert.DoesNotContain("-f", _runs.Single().Arguments);
    }

    [Fact]
    public async Task AFailedCommand_SaysWhatHelmSaid()
    {
        var charts = Create(_ => (1, "", "Error: chart \"nope\" matching 1.0.0 not found in bitnami index"));

        var e = await Assert.ThrowsAsync<HelmCommandException>(() => charts.ShowAsync("bitnami/nope", "1.0.0", "readme"));

        Assert.Contains("not found in bitnami index", e.Message);
    }

    [Fact]
    public async Task Search_RefusesOddCharacters() =>
        await Assert.ThrowsAsync<HelmArgumentException>(() => Create(_ => (0, "[]", "")).SearchAsync("nginx --set x"));
}
