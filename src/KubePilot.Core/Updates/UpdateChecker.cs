using System.Net.Http.Headers;
using System.Text.Json;

namespace KubePilot.Updates;

/// <summary>A newer release than the one running.</summary>
public sealed record AvailableUpdate(string Version, string Url, DateTimeOffset? PublishedAt);

/// <summary>
/// Asks GitHub for the latest release and says whether it's newer than this build. The request carries nothing about
/// the user or their clusters: just a generic User-Agent (GitHub requires one).
/// </summary>
public sealed class UpdateChecker(HttpClient http, string repository, string currentVersion)
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(12);

    /// <summary>The newer release, or null when this build is current (or the check failed: it's never worth an error).</summary>
    public async Task<AvailableUpdate?> CheckAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases/latest");
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue($"{AppIdentity.DisplayName}-update-check", "1"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null; // no releases yet (404), rate-limited, offline...
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            var url = root.TryGetProperty("html_url", out var u) ? u.GetString() : null;
            DateTimeOffset? published = root.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String
                ? DateTimeOffset.Parse(p.GetString()!, System.Globalization.CultureInfo.InvariantCulture)
                : null;

            if (tag is null || url is null || !IsNewer(tag, currentVersion))
            {
                return null;
            }

            return new AvailableUpdate(tag.TrimStart('v', 'V'), url, published);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// "v0.2.0" against the running "0.1.0" (or "0.1.0-ci.57": a CI build of 0.1.0 is older than the 0.1.0 release
    /// only in name, so it compares by its numbers and is offered strictly newer releases).
    /// </summary>
    public static bool IsNewer(string releaseTag, string currentVersion) =>
        Parse(releaseTag) is { } release && Parse(currentVersion) is { } current && release > current;

    private static Version? Parse(string text)
    {
        var numbers = text.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        if (!System.Version.TryParse(numbers, out var version))
        {
            return null;
        }

        // 0.2 and 0.2.0 must compare equal
        return new Version(version.Major, version.Minor, Math.Max(version.Build, 0));
    }
}
