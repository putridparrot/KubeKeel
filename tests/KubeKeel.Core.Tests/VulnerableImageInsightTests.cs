using KubeKeel.Insights;
using KubeKeel.Resources;
using KubeKeel.Security;
using static KubeKeel.Core.Tests.FakeKubeApi;

namespace KubeKeel.Core.Tests;

/// <summary>Image scans as Insights findings (and on the Overview / Problems pages), from scans already run.</summary>
public class VulnerableImageInsightTests
{
    private static readonly DateTimeOffset Now = new(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static InsightRule Rule => InsightRules.Load(null).Rules.Single(r => r.Id == "vulnerable-image");

    private static KubeObject Deployment => new(Json("""
        {"metadata":{"name":"web","namespace":"shop","uid":"d1"},"spec":{"template":{"spec":{"containers":[{"name":"app","image":"nginx:1.25"}]}}}}
        """), "Deployment", "apps/v1");

    private static KubeObject ReplicaSet => new(Json("""
        {"metadata":{"name":"web-1","namespace":"shop","uid":"r1","ownerReferences":[{"kind":"Deployment","name":"web","uid":"d1","controller":true}]}}
        """), "ReplicaSet", "apps/v1");

    private static KubeObject Pod(string name) => new(Json(
        "{\"metadata\":{\"name\":\"" + name + "\",\"namespace\":\"shop\",\"ownerReferences\":[{\"kind\":\"ReplicaSet\",\"name\":\"web-1\",\"uid\":\"r1\",\"controller\":true}]}," +
        "\"spec\":{\"containers\":[{\"name\":\"app\",\"image\":\"nginx:1.25\"}]}," +
        "\"status\":{\"containerStatuses\":[{\"name\":\"app\",\"imageID\":\"docker-pullable://nginx@sha256:abc\"}]}}"), "Pod", "v1");

    private static ImageScan Scan(string image, params VulnerabilitySeverity[] severities) =>
        new(image, Now, severities.Select((s, i) => new Vulnerability($"CVE-2024-{i:0000}", s, "openssl", "3.0.11", i % 2 == 0 ? "3.0.13" : null, null, null)).ToList());

    private static Func<string, ImageScan?> Scans(params ImageScan[] scans) =>
        reference => scans.FirstOrDefault(s => s.Image == reference);

    [Fact]
    public void AScannedImage_IsOneFindingOnItsDeployment_NotOnePerPod()
    {
        var input = new InsightInput([Deployment, ReplicaSet, Pod("web-1-a"), Pod("web-1-b")], Now)
        {
            ImageScans = Scans(Scan("nginx@sha256:abc", VulnerabilitySeverity.Critical, VulnerabilitySeverity.High, VulnerabilitySeverity.Medium))
        };

        var finding = Assert.Single(InsightEngine.Evaluate([Rule], input));

        Assert.Equal(("Deployment", "web"), (finding.Object.Kind, finding.Object.Name));
        Assert.Equal(InsightSeverity.Critical, finding.Severity);
        Assert.Equal("app runs nginx:1.25: 1 critical, 1 high known vulnerabilities (1 fixable)", finding.Message);
        Assert.Contains(finding.Evidence, e => e.Label == "CVE-2024-0000" && e.Value.Contains("fixed in 3.0.13"));
        Assert.DoesNotContain(finding.Evidence, e => e.Value.StartsWith("medium", StringComparison.Ordinal)); // only what needs doing
    }

    [Fact]
    public void OnlyHighOnes_AreAWarning_AndOnlyMediumOrLow_IsNothing()
    {
        Assert.Equal(InsightSeverity.Warning, Assert.Single(InsightEngine.Evaluate([Rule],
            new InsightInput([Deployment], Now) { ImageScans = Scans(Scan("nginx:1.25", VulnerabilitySeverity.High)) })).Severity);

        Assert.Empty(InsightEngine.Evaluate([Rule],
            new InsightInput([Deployment], Now) { ImageScans = Scans(Scan("nginx:1.25", VulnerabilitySeverity.Medium, VulnerabilitySeverity.Low)) }));
    }

    [Fact]
    public void Unscanned_OrFailedScans_GiveNoFindings()
    {
        Assert.Empty(InsightEngine.Evaluate([Rule], new InsightInput([Deployment], Now)));
        Assert.Empty(InsightEngine.Evaluate([Rule], new InsightInput([Deployment], Now)
        {
            ImageScans = Scans(new ImageScan("nginx:1.25", Now, [], "Trivy isn't installed"))
        }));
    }

    [Fact]
    public void APodOnItsOwn_IsReportedOnItself()
    {
        // the details panel: one pod, no owner listed
        var finding = Assert.Single(InsightEngine.Evaluate([Rule], new InsightInput([Pod("web-1-a")], Now)
        {
            Complete = false,
            ImageScans = Scans(Scan("nginx@sha256:abc", VulnerabilitySeverity.Critical))
        }));

        Assert.Equal("Pod", finding.Object.Kind);
    }

    [Fact]
    public void Vulnerable_IsOnePerImage_WithItsPods_WorstFirst()
    {
        var other = new KubeObject(Json("""
            {"metadata":{"name":"api","namespace":"shop"},"spec":{"containers":[{"name":"api","image":"api:2"}]}}
            """), "Pod", "v1");
        var scans = Scans(Scan("nginx@sha256:abc", VulnerabilitySeverity.High), Scan("api:2", VulnerabilitySeverity.Critical, VulnerabilitySeverity.Critical));

        var vulnerable = ImageScanner.Vulnerable([Pod("web-1-a"), Pod("web-1-b"), other], scans);

        Assert.Equal(["api:2", "nginx:1.25"], vulnerable.Select(v => v.Image.Image));
        Assert.Equal(2, vulnerable[1].Pods.Count);
        Assert.Equal("1 high (1 fixable) · on 2 pods", vulnerable[1].Summary);
    }

    [Fact]
    public void TheProblemsPage_ListsAVulnerableImage_OnceScanned()
    {
        var types = new OverviewTypes(null, null, null, null, null, null, null, null, null, null);
        var pods = new[] { Pod("web-1-a"), Pod("web-1-b") };

        var without = ClusterFindings.From(types, [], pods, [], [], [], [], podsListed: true, Now);
        var with = ClusterFindings.From(types, [], pods, [], [], [], [], podsListed: true, Now,
            Scans(Scan("nginx@sha256:abc", VulnerabilitySeverity.Critical)));

        Assert.DoesNotContain(without.Findings, f => f.Label.StartsWith("image/", StringComparison.Ordinal));
        var finding = Assert.Single(with.Findings, f => f.Label.StartsWith("image/", StringComparison.Ordinal));
        Assert.Equal("image/nginx:1.25", finding.Label);
        Assert.True(finding.Severe);
    }
}
