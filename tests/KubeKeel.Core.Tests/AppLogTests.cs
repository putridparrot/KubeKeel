using KubeKeel.Clusters;
using KubeKeel.Logging;
using KubeKeel.Settings;

namespace KubeKeel.Core.Tests;

public class AppLogTests
{
    private DateTimeOffset _now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("Authorization: Bearer abcdef0123456789xyz", "Bearer [redacted]")]
    [InlineData("""{"token":"s3cr3t-t0ken-value"}""", "\"token\":\"[redacted]")]
    [InlineData("password=hunter2hunter2", "password=[redacted]")]
    [InlineData("client-key-data: LS0tLS1CRUdJTiBSU0Eg", "client-key-data: [redacted]")]
    [InlineData("eyJhbGciOiJSUzI1NiIsImtpZCI6Ij.eyJpc3MiOiJrdWJlcm5ldGVzL3NlcnZpY2VhY2NvdW50.c2lnbmF0dXJlLXZhbHVlLWhlcmU", "[redacted-jwt]")]
    public void Secrets_AreBlankedOut(string text, string expected)
    {
        var redacted = AppLog.Redact(text);

        Assert.Contains(expected, redacted);
        Assert.DoesNotContain("s3cr3t", redacted);
        Assert.DoesNotContain("hunter2", redacted);
    }

    [Fact]
    public void TheHomeFolder_ShowsAsTilde()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        Assert.Equal("~/.kube/config", AppLog.Redact(home.Replace('\\', '/') + "/.kube/config"));
    }

    [Fact]
    public void Lines_GoToTodaysFile_AndTheRecentOnesAreKept()
    {
        using var temp = new TempKubeConfig();
        var log = new AppLog(temp.Directory, () => _now);

        log.Info("App", "starting");
        log.Error("Watcher", "list failed", new InvalidOperationException("boom"));

        var file = Path.Combine(temp.Directory, "kubekeel-20261129.log");
        Assert.Equal(file, log.CurrentFile);
        var text = File.ReadAllText(file);
        Assert.Contains("INFO  App: starting", text);
        Assert.Contains("ERROR Watcher: list failed", text);
        Assert.Contains("InvalidOperationException: boom", text);
        Assert.Contains(log.Recent(10), l => l.Contains("starting"));
    }

    [Fact]
    public void OldFiles_AreDeleted_AWeekOn()
    {
        using var temp = new TempKubeConfig();
        var old = Path.Combine(temp.Directory, "kubekeel-20261101.log");
        var recent = Path.Combine(temp.Directory, "kubekeel-20261128.log");
        File.WriteAllText(old, "x");
        File.WriteAllText(recent, "x");
        File.SetLastWriteTimeUtc(old, _now.AddDays(-20).UtcDateTime);
        File.SetLastWriteTimeUtc(recent, _now.AddDays(-1).UtcDateTime);

        _ = new AppLog(temp.Directory, () => _now);

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
    }

    [Fact]
    public void AFileStopsGrowing_AtItsCap()
    {
        using var temp = new TempKubeConfig();
        var log = new AppLog(temp.Directory, () => _now);
        File.WriteAllText(log.CurrentFile!, new string('x', (int)AppLog.MaxFileBytes + 10));

        log.Warn("Loop", "again");

        Assert.Equal(AppLog.MaxFileBytes + 10, new FileInfo(log.CurrentFile!).Length);
        Assert.Contains(log.Recent(1), l => l.Contains("again")); // still in the recent lines
    }

    [Fact]
    public async Task TheReport_DescribesTheSetup_WithoutNamesServersOrCredentials()
    {
        using var temp = new TempKubeConfig();
        var config = temp.Write("config", """
            apiVersion: v1
            kind: Config
            clusters:
              - name: secret-cluster
                cluster: { server: "https://prod-internal.example.corp:6443" }
            users:
              - name: alice
                user: { token: "abcd-very-secret-token" }
            contexts:
              - name: customer-x-prod
                context: { cluster: secret-cluster, user: alice }
            current-context: customer-x-prod
            """);
        using var clusters = new ClusterManager([config], () => TimeSpan.FromMilliseconds(300));
        var log = new AppLog(null);
        log.Warn("Test", "something to see");

        var report = await DiagnosticsReport.BuildAsync(clusters, "customer-x-prod", new AppSettings { ProtectedContexts = ["customer-x-prod"] }, log);

        Assert.Contains("Contexts: 1", report);
        Assert.Contains("signs in with a token or certificate, protected", report);
        Assert.Contains("something to see", report);
        Assert.Contains("## Tools", report);
        Assert.DoesNotContain("customer-x-prod", report);
        Assert.DoesNotContain("prod-internal.example.corp", report); // not even in the connect error
        Assert.Contains("<server 1>", report);
        Assert.DoesNotContain("abcd-very-secret-token", report);
        Assert.DoesNotContain("alice", report);
    }
}
