using KubeKeel.Clusters;
using KubeKeel.Resources;
using KubeKeel.Security;
using static KubeKeel.Core.Tests.FakeKubeApi;

namespace KubeKeel.Core.Tests;

public class ImageScannerTests
{
    // trimmed from `trivy image --format json` (schema 2)
    private const string TrivyJson = """
        {"SchemaVersion":2,"ArtifactName":"nginx:1.25","Results":[
          {"Target":"nginx:1.25 (debian 12.4)","Class":"os-pkgs","Type":"debian","Vulnerabilities":[
            {"VulnerabilityID":"CVE-2024-0001","PkgName":"openssl","InstalledVersion":"3.0.11-1","FixedVersion":"3.0.13-1","Severity":"HIGH","Title":"openssl: a bug","PrimaryURL":"https://avd.aquasec.com/nvd/cve-2024-0001"},
            {"VulnerabilityID":"CVE-2024-0002","PkgName":"zlib","InstalledVersion":"1.2.13","FixedVersion":"","Severity":"CRITICAL","Title":"zlib: worse"},
            {"VulnerabilityID":"CVE-2024-0003","PkgName":"curl","InstalledVersion":"7.88","FixedVersion":"7.88.2","Severity":"CRITICAL"},
            {"VulnerabilityID":"CVE-2024-0001","PkgName":"openssl","InstalledVersion":"3.0.11-1","FixedVersion":"3.0.13-1","Severity":"HIGH"},
            {"VulnerabilityID":"CVE-2023-9999","PkgName":"bash","InstalledVersion":"5.2","Severity":"LOW"}]},
          {"Target":"app/package-lock.json","Class":"lang-pkgs","Type":"npm"}]}
        """;

    [Fact]
    public void Parse_ReadsEveryResult_WorstFirst_FixableBeforeNot()
    {
        var found = ImageScanner.Parse(TrivyJson);

        Assert.Equal(["CVE-2024-0003", "CVE-2024-0002", "CVE-2024-0001", "CVE-2023-9999"], found.Select(v => v.Id));
        Assert.Equal("7.88.2", found[0].FixedVersion);
        Assert.Null(found[1].FixedVersion); // "" means no fix yet
        Assert.Equal(VulnerabilitySeverity.Low, found[3].Severity);
    }

    [Fact]
    public void Summary_CountsBySeverity()
    {
        var scan = new ImageScan("nginx:1.25", DateTimeOffset.UtcNow, ImageScanner.Parse(TrivyJson));

        Assert.Equal("2 critical, 1 high, 1 low", scan.Summary);
        Assert.Equal("no known vulnerabilities", (scan with { Vulnerabilities = [] }).Summary);
    }

    [Fact]
    public void APod_IsScannedByTheDigestItRuns()
    {
        var pod = new KubeObject(Json("""
            {"metadata":{"name":"web","namespace":"shop"},
             "spec":{"initContainers":[{"name":"init","image":"busybox:1.36"}],"containers":[{"name":"app","image":"nginx:1.25"},{"name":"local","image":"myapp:dev"}]},
             "status":{"containerStatuses":[
               {"name":"app","imageID":"docker-pullable://nginx@sha256:abc123"},
               {"name":"local","imageID":"sha256:def456"}]}}
            """), "Pod", "v1");

        var images = ImageScanner.ImagesOf(pod);

        Assert.Equal(["init", "app", "local"], images.Select(i => i.Container));
        Assert.Equal("nginx@sha256:abc123", images[1].Reference);
        Assert.Equal("myapp:dev", images[2].Reference); // a local image with no repository: by its name
        Assert.Equal("busybox:1.36", images[0].Reference);
    }

    [Fact]
    public void AWorkload_IsScannedByItsTemplatesImages()
    {
        var cronJob = new KubeObject(Json("""
            {"metadata":{"name":"report"},"spec":{"jobTemplate":{"spec":{"template":{"spec":{"containers":[{"name":"r","image":"report:2"}]}}}}}}
            """), "CronJob", "batch/v1");

        Assert.Equal("report:2", Assert.Single(ImageScanner.ImagesOf(cronJob)).Reference);
    }

    [Fact]
    public async Task AScan_RunsTrivy_AndIsRemembered()
    {
        var runs = new List<CliInvocation>();
        var scanner = new ImageScanner((invocation, _) =>
        {
            runs.Add(invocation);
            return Task.FromResult(new CliResult(0, TrivyJson, ""));
        });

        var scan = await scanner.ScanAsync("nginx@sha256:abc123");

        Assert.Null(scan.Problem);
        Assert.Equal(4, scan.Vulnerabilities.Count);
        Assert.Equal("trivy", runs.Single().Program);
        Assert.Equal("nginx@sha256:abc123", runs.Single().Arguments[^1]);
        Assert.Same(scan, scanner.Last("nginx@sha256:abc123"));
        Assert.False(scanner.IsScanning("nginx@sha256:abc123")); // done, even when the answer came straight back

        await scanner.ScanAsync("nginx@sha256:abc123");
        Assert.Equal(2, runs.Count); // scanning again runs again
    }

    [Fact]
    public async Task NoTrivy_SaysHowToInstallIt_AndIsNotRemembered()
    {
        var scanner = new ImageScanner((_, _) => Task.FromResult(new CliResult(-1, "", "", NotFound: true)));

        var scan = await scanner.ScanAsync("nginx:1.25");

        Assert.Contains("winget install AquaSecurity.Trivy", scan.Problem);
        Assert.Null(scanner.Last("nginx:1.25")); // installed later: the next scan runs
    }

    [Fact]
    public async Task APrivateImage_SaysToSignIn()
    {
        var scanner = new ImageScanner((_, _) => Task.FromResult(new CliResult(1, "", "FATAL: unable to pull: UNAUTHORIZED: authentication required")));

        var scan = await scanner.ScanAsync("myregistry.azurecr.io/app:1");

        Assert.Contains("docker login", scan.Problem);
    }

    [Theory]
    [InlineData("nginx:1.25", true)]
    [InlineData("myregistry.azurecr.io/team/app@sha256:abc", true)]
    [InlineData("--config=/etc/passwd", false)]
    [InlineData("nginx; rm -rf /", false)]
    public void OnlyImageReferences_ReachTrivy(string reference, bool safe) => Assert.Equal(safe, ImageScanner.IsSafe(reference));

    [Fact]
    public async Task AskingAgainWhileItScans_WaitsForTheSameScan()
    {
        var release = new TaskCompletionSource<CliResult>();
        var runs = 0;
        var scanner = new ImageScanner((_, _) =>
        {
            Interlocked.Increment(ref runs);
            return release.Task;
        });

        var first = scanner.ScanAsync("nginx:1.25");
        var second = scanner.ScanAsync("nginx:1.25");
        Assert.True(scanner.IsScanning("nginx:1.25"));
        release.SetResult(new CliResult(0, TrivyJson, ""));

        Assert.Same(await first, await second);
        Assert.Equal(1, runs);
    }
}
