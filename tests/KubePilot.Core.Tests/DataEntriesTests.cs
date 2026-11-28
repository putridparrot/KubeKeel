using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class DataEntriesTests
{
    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void ConfigMap_TextAndBinaryData()
    {
        var configMap = new KubeObject(Json("""
            {"metadata":{"name":"cfg"},"data":{"mode":"prod","app.json":"{\"a\":1}"},"binaryData":{"logo.png":"LOGO"}}
            """.Replace("LOGO", Convert.ToBase64String(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x00, 0x01 }))), "ConfigMap", "v1");

        var entries = DataEntries.OfConfigMap(configMap);

        Assert.Equal(["app.json", "logo.png", "mode"], entries.Select(e => e.Key));
        Assert.Equal("prod", entries[2].Text);
        Assert.True(entries[1].IsBinary);
        Assert.Equal(6, entries[1].Size);
    }

    [Fact]
    public void Secret_DecodesText_AndSpotsBinary()
    {
        var secret = new KubeObject(Json("""
            {"metadata":{"name":"db"},"type":"Opaque","data":{"password":"PASSWORD","key.bin":"BINARY"}}
            """.Replace("PASSWORD", B64("s3cret")).Replace("BINARY", Convert.ToBase64String(new byte[] { 0, 1, 2, 255 }))), "Secret", "v1");

        var entries = DataEntries.OfSecret(secret);

        Assert.Equal(("password", "s3cret", 6), (entries[1].Key, entries[1].Text, entries[1].Size));
        Assert.True(entries[0].IsBinary);
    }

    [Fact]
    public void Certificate_SubjectNamesAndExpiry()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=web.shop.svc", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("web.example.com");
        request.CertificateExtensions.Add(san.Build());
        var notAfter = DateTimeOffset.UtcNow.AddDays(10);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), notAfter);
        var pem = cert.ExportCertificatePem();

        var info = DataEntries.Certificate(pem)!;

        Assert.Equal("CN=web.shop.svc", info.Subject);
        Assert.Equal(["web.example.com"], info.DnsNames);
        Assert.True(info.IsExpiringSoon(DateTimeOffset.UtcNow));
        Assert.True(info.IsExpired(notAfter.AddDays(1)));
        Assert.Null(DataEntries.Certificate("not a certificate"));
    }

    [Fact]
    public void Registries_FromDockerConfigJson()
    {
        Assert.Equal(["ghcr.io", "myreg.azurecr.io"],
            DataEntries.Registries("""{"auths":{"ghcr.io":{"auth":"x"},"myreg.azurecr.io":{"auth":"y"}}}"""));
        Assert.Empty(DataEntries.Registries("garbage"));
    }
}
