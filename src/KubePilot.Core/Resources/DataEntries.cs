using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace KubePilot.Resources;

/// <summary>One key of a ConfigMap or Secret.</summary>
/// <param name="Text">The value as text, when it is text (UTF-8 without control characters); null for binary.</param>
/// <param name="Size">The value's size in bytes.</param>
public sealed record DataEntry(string Key, string? Text, int Size, bool FromBinaryData = false)
{
    public bool IsBinary => Text is null;
}

/// <summary>What a certificate in a Secret says, for spotting expiry before it causes an outage.</summary>
public sealed record CertificateInfo(string Subject, string Issuer, IReadOnlyList<string> DnsNames, DateTimeOffset NotBefore, DateTimeOffset NotAfter)
{
    public bool IsExpired(DateTimeOffset now) => now > NotAfter;

    /// <summary>Within 30 days of expiry (renewal should have happened by now).</summary>
    public bool IsExpiringSoon(DateTimeOffset now) => !IsExpired(now) && NotAfter - now < TimeSpan.FromDays(30);
}

/// <summary>Reads ConfigMap and Secret data for display: decoded, text or binary, certificates and registries picked out.</summary>
public static class DataEntries
{
    /// <summary>A ConfigMap's data (text) and binaryData (base64), by key.</summary>
    public static IReadOnlyList<DataEntry> OfConfigMap(KubeObject configMap)
    {
        var entries = Map(configMap, "data").Select(p => new DataEntry(p.Key, p.Value, Encoding.UTF8.GetByteCount(p.Value))).ToList();
        entries.AddRange(Map(configMap, "binaryData").Select(p => Decode(p.Key, p.Value, fromBinaryData: true)));
        return entries.OrderBy(e => e.Key, StringComparer.Ordinal).ToList();
    }

    /// <summary>A Secret's data, decoded from base64 (stringData is write-only, so never in what the API returns).</summary>
    public static IReadOnlyList<DataEntry> OfSecret(KubeObject secret) =>
        Map(secret, "data").Select(p => Decode(p.Key, p.Value)).OrderBy(e => e.Key, StringComparer.Ordinal).ToList();

    public static DataEntry Decode(string key, string base64, bool fromBinaryData = false)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return new DataEntry(key, null, 0, fromBinaryData);
        }

        return new DataEntry(key, AsText(bytes), bytes.Length, fromBinaryData);
    }

    /// <summary>The bytes as text when they're valid UTF-8 without control characters (other than newlines and tabs).</summary>
    public static string? AsText(byte[] bytes)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        return text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) ? null : text;
    }

    /// <summary>The first certificate in a PEM value (e.g. tls.crt, ca.crt); null when there isn't one.</summary>
    public static CertificateInfo? Certificate(string? pem)
    {
        if (pem is null || !pem.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using var cert = X509Certificate2.CreateFromPem(pem);
            var dnsNames = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>()
                .SelectMany(e => e.EnumerateDnsNames())
                .ToList();
            return new CertificateInfo(cert.Subject, cert.Issuer, dnsNames,
                new DateTimeOffset(cert.NotBefore.ToUniversalTime(), TimeSpan.Zero), new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero));
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The registries a kubernetes.io/dockerconfigjson (or dockercfg) Secret logs in to.</summary>
    public static IReadOnlyList<string> Registries(string? dockerConfigJson)
    {
        if (string.IsNullOrWhiteSpace(dockerConfigJson))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(dockerConfigJson);
            var root = document.RootElement;
            var auths = root.TryGetProperty("auths", out var a) ? a : root; // .dockercfg has no "auths" wrapper
            return auths.ValueKind == JsonValueKind.Object ? auths.EnumerateObject().Select(p => p.Name).ToList() : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IEnumerable<KeyValuePair<string, string>> Map(KubeObject item, string property) =>
        item.Get(property) is { ValueKind: JsonValueKind.Object } map
            ? map.EnumerateObject().Select(p => new KeyValuePair<string, string>(p.Name, p.Value.GetString() ?? ""))
            : [];
}
