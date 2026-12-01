using System.Collections.Concurrent;
using System.Text.Json;
using KubeKeel.Clusters;
using KubeKeel.Resources;

namespace KubeKeel.Security;

public enum VulnerabilitySeverity
{
    Unknown,
    Low,
    Medium,
    High,
    Critical
}

/// <summary>One known vulnerability in a package of an image.</summary>
/// <param name="FixedVersion">The version that fixes it, or null when there's no fix yet.</param>
public sealed record Vulnerability(string Id, VulnerabilitySeverity Severity, string Package, string InstalledVersion, string? FixedVersion, string? Title, string? Url);

/// <summary>An image's scan: its vulnerabilities, worst first, or why it couldn't be scanned.</summary>
public sealed record ImageScan(string Image, DateTimeOffset ScannedAt, IReadOnlyList<Vulnerability> Vulnerabilities, string? Problem = null)
{
    public int Count(VulnerabilitySeverity severity) => Vulnerabilities.Count(v => v.Severity == severity);

    /// <summary>"2 critical, 5 high, 11 medium" (the severities found), or "no known vulnerabilities".</summary>
    public string Summary =>
        Problem is not null ? "not scanned"
        : Vulnerabilities.Count == 0 ? "no known vulnerabilities"
        : string.Join(", ", new[] { VulnerabilitySeverity.Critical, VulnerabilitySeverity.High, VulnerabilitySeverity.Medium, VulnerabilitySeverity.Low, VulnerabilitySeverity.Unknown }
            .Where(s => Count(s) > 0).Select(s => $"{Count(s)} {s.ToString().ToLowerInvariant()}"));
}

/// <summary>An image an object runs: the container, and the reference to scan.</summary>
/// <param name="Reference">What's scanned: the digest it runs (repo@sha256:…) where the pod reports it, else its image as written.</param>
public sealed record ContainerImage(string Container, string Image, string Reference);

/// <summary>
/// Scans images for known vulnerabilities with Trivy (Lens Pro's image scan), when it's installed: <c>trivy image
/// --format json</c>, as the user would. Scans are slow (the first one downloads Trivy's database), so they're run on
/// request and remembered for a day per image. Private images need Trivy to be able to pull them (it uses Docker's
/// credentials).
/// </summary>
public sealed class ImageScanner(Func<CliInvocation, CancellationToken, Task<CliResult>>? run = null)
{
    public static readonly TimeSpan Remembered = TimeSpan.FromDays(1);
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(15);

    private readonly Func<CliInvocation, CancellationToken, Task<CliResult>> _run =
        run ?? ((invocation, token) => CloudClusters.RunProcessAsync(invocation, Timeout, token));
    private readonly ConcurrentDictionary<string, ImageScan> _scans = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<ImageScan>> _running = new(StringComparer.Ordinal);

    public const string InstallHint = "Install Trivy (Windows: winget install AquaSecurity.Trivy; macOS: brew install trivy; Linux: see trivy.dev), then scan again.";

    /// <summary>The last scan of an image, if it's recent enough to show.</summary>
    public ImageScan? Last(string reference) =>
        _scans.TryGetValue(reference, out var scan) && DateTimeOffset.UtcNow - scan.ScannedAt < Remembered ? scan : null;

    public bool IsScanning(string reference) => _running.ContainsKey(reference);

    private long _version;

    /// <summary>Goes up with every scan that finishes, so pages showing scan results know to look again.</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>Scans an image (one scan at a time per image; asking again while it runs waits for that one).</summary>
    public Task<ImageScan> ScanAsync(string reference, CancellationToken cancellationToken = default)
    {
        // stored before the work starts, so the work can't finish (and clear it) before it's there
        var created = new TaskCompletionSource<ImageScan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = _running.GetOrAdd(reference, created.Task);
        if (ReferenceEquals(running, created.Task))
        {
            _ = CompleteAsync(reference, created);
        }

        return running.WaitAsync(cancellationToken);
    }

    // no longer "scanning" by the time anyone sees the result
    private async Task CompleteAsync(string reference, TaskCompletionSource<ImageScan> scan)
    {
        ImageScan result;
        try
        {
            result = await RunAsync(reference);
        }
        catch (Exception e)
        {
            result = new ImageScan(reference, DateTimeOffset.UtcNow, [], $"The scan failed: {e.Message}");
        }

        _running.TryRemove(new KeyValuePair<string, Task<ImageScan>>(reference, scan.Task));
        Interlocked.Increment(ref _version);
        scan.SetResult(result);
    }

    private async Task<ImageScan> RunAsync(string reference)
    {
        try
        {
            if (!IsSafe(reference))
            {
                return Done(new ImageScan(reference, DateTimeOffset.UtcNow, [], $"\"{reference}\" isn't an image reference KubeKeel can pass to Trivy."));
            }

            var result = await _run(new CliInvocation("trivy",
                ["image", "--format", "json", "--quiet", "--scanners", "vuln", "--timeout", "14m", reference],
                new Dictionary<string, string>()), CancellationToken.None);
            if (result.NotFound)
            {
                return new ImageScan(reference, DateTimeOffset.UtcNow, [], $"Trivy isn't installed (or isn't on the PATH KubeKeel sees). {InstallHint}");
            }

            if (result.ExitCode != 0)
            {
                var said = LastLine(result.Error.Length > 0 ? result.Error : result.Output);
                return new ImageScan(reference, DateTimeOffset.UtcNow, [],
                    said.Contains("UNAUTHORIZED", StringComparison.OrdinalIgnoreCase) || said.Contains("denied", StringComparison.OrdinalIgnoreCase)
                        ? $"Trivy couldn't pull it (a private registry: sign in with docker login so Trivy can use the credentials): {said}"
                        : $"Trivy couldn't scan it: {said}");
            }

            return Done(new ImageScan(reference, DateTimeOffset.UtcNow, Parse(result.Output)));
        }
        catch (JsonException e)
        {
            return new ImageScan(reference, DateTimeOffset.UtcNow, [], $"Trivy's answer couldn't be read: {e.Message}");
        }
    }

    private ImageScan Done(ImageScan scan)
    {
        _scans[scan.Image] = scan;
        return scan;
    }

    /// <summary>Trivy's JSON (schema 2): every result's vulnerabilities, worst first, each CVE once per package.</summary>
    public static IReadOnlyList<Vulnerability> Parse(string json)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        if (!document.RootElement.TryGetProperty("Results", out var results) || results.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return results.EnumerateArray()
            .Where(r => r.TryGetProperty("Vulnerabilities", out var v) && v.ValueKind == JsonValueKind.Array)
            .SelectMany(r => r.GetProperty("Vulnerabilities").EnumerateArray())
            .Select(v => new Vulnerability(
                Str(v, "VulnerabilityID") ?? "?",
                Enum.TryParse<VulnerabilitySeverity>(Str(v, "Severity"), ignoreCase: true, out var s) ? s : VulnerabilitySeverity.Unknown,
                Str(v, "PkgName") ?? "?",
                Str(v, "InstalledVersion") ?? "",
                Str(v, "FixedVersion") is { Length: > 0 } fixedIn ? fixedIn : null,
                Str(v, "Title"),
                Str(v, "PrimaryURL")))
            .DistinctBy(v => (v.Id, v.Package, v.InstalledVersion))
            .OrderByDescending(v => v.Severity)
            .ThenBy(v => v.FixedVersion is null) // fixable first: something can be done about those
            .ThenBy(v => v.Package, StringComparer.Ordinal)
            .ThenBy(v => v.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// The images an object runs: a pod's containers (by the digest it runs, where the pod reports it), or a workload's
    /// pod template's. Init containers too.
    /// </summary>
    public static IReadOnlyList<ContainerImage> ImagesOf(KubeObject item)
    {
        var spec = item.Kind switch
        {
            "Pod" => item.Get("spec"),
            "CronJob" => item.Get("spec", "jobTemplate", "spec", "template", "spec"),
            _ => item.Get("spec", "template", "spec")
        };
        if (spec is not { ValueKind: JsonValueKind.Object } podSpec)
        {
            return [];
        }

        // a running pod's status says which digest each container really runs (a tag can move)
        var digests = item.Kind == "Pod"
            ? item.GetArray("status", "containerStatuses").Concat(item.GetArray("status", "initContainerStatuses"))
                .Select(s => (Name: Str(s, "name"), Digest: Digest(Str(s, "imageID"))))
                .Where(s => s.Name is not null && s.Digest is not null)
                .ToDictionary(s => s.Name!, s => s.Digest!, StringComparer.Ordinal)
            : new Dictionary<string, string>();

        return new[] { "initContainers", "containers" }
            .SelectMany(key => podSpec.TryGetProperty(key, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : Enumerable.Empty<JsonElement>())
            .Select(c => (Name: Str(c, "name") ?? "?", Image: Str(c, "image")))
            .Where(c => c.Image is { Length: > 0 })
            .Select(c => new ContainerImage(c.Name, c.Image!, digests.GetValueOrDefault(c.Name) ?? c.Image!))
            .ToList();
    }

    /// <summary>An image that's been scanned and has critical or high vulnerabilities, with the pods running it.</summary>
    public sealed record VulnerableImage(ContainerImage Image, ImageScan Scan, IReadOnlyList<KubeObject> Pods)
    {
        public int Critical => Scan.Count(VulnerabilitySeverity.Critical);
        public int High => Scan.Count(VulnerabilitySeverity.High);

        /// <summary>"2 critical, 5 high (3 fixable) · on 4 pods".</summary>
        public string Summary =>
            $"{string.Join(", ", new[] { Critical > 0 ? $"{Critical} critical" : null, High > 0 ? $"{High} high" : null }.OfType<string>())}" +
            $" ({Scan.Vulnerabilities.Count(v => v.Severity >= VulnerabilitySeverity.High && v.FixedVersion is not null)} fixable)" +
            (Pods.Count > 1 ? $" · on {Pods.Count} pods" : "");
    }

    /// <summary>
    /// The scanned images among these pods with critical or high vulnerabilities (medium and low aren't a problem to
    /// list), one per image whatever how many pods run it, worst first. Only images already scanned count.
    /// </summary>
    public static IReadOnlyList<VulnerableImage> Vulnerable(IEnumerable<KubeObject> pods, Func<string, ImageScan?> scans) =>
        pods.Where(p => p.Kind == "Pod")
            .SelectMany(p => ImagesOf(p).Select(i => (Pod: p, Image: i, Scan: scans(i.Reference) ?? scans(i.Image))))
            .Where(x => x.Scan is { Problem: null } s && s.Vulnerabilities.Any(v => v.Severity >= VulnerabilitySeverity.High))
            .GroupBy(x => x.Scan!.Image, StringComparer.Ordinal)
            .Select(g => new VulnerableImage(g.First().Image, g.First().Scan!, g.Select(x => x.Pod).Distinct().ToList()))
            .OrderByDescending(v => v.Critical).ThenByDescending(v => v.High)
            .ToList();

    // "docker-pullable://nginx@sha256:…" or "docker.io/library/nginx@sha256:…" → "nginx@sha256:…" (scannable); a bare
    // "sha256:…" (a local image with no repository) can't be pulled, so it's not used
    private static string? Digest(string? imageId)
    {
        if (imageId is null)
        {
            return null;
        }

        var id = imageId.Contains("://", StringComparison.Ordinal) ? imageId[(imageId.IndexOf("://", StringComparison.Ordinal) + 3)..] : imageId;
        return id.Contains("@sha256:", StringComparison.Ordinal) ? id : null;
    }

    // image references go on Trivy's command line: registry/repo[:tag][@sha256:…], nothing else
    public static bool IsSafe(string reference) =>
        reference.Length is > 0 and < 512 && !reference.StartsWith('-') &&
        reference.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '/' or ':' or '@');

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string LastLine(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var line = lines.LastOrDefault() ?? "(nothing)";
        return line.Length > 400 ? line[..400] + "…" : line;
    }
}
