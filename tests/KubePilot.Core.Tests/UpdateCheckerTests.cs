using System.Net;
using KubePilot.Updates;

namespace KubePilot.Core.Tests;

public class UpdateCheckerTests
{
    private sealed class Handler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private const string Release = """
        {"tag_name":"v0.3.0","html_url":"https://github.com/putridparrot/KubePilot/releases/tag/v0.3.0","published_at":"2026-11-20T10:00:00Z"}
        """;

    [Theory]
    [InlineData("v0.3.0", "0.2.0", true)]
    [InlineData("v0.3.0", "0.3.0", false)]
    [InlineData("v0.3", "0.3.0", false)]
    [InlineData("v0.3.0", "0.2.9-ci.57", true)]
    [InlineData("v0.3.0", "0.3.0-ci.12", false)]
    [InlineData("v1.0.0", "0.9.9", true)]
    [InlineData("nonsense", "0.1.0", false)]
    public void IsNewer_ComparesVersionNumbers(string tag, string current, bool newer)
    {
        Assert.Equal(newer, UpdateChecker.IsNewer(tag, current));
    }

    [Fact]
    public async Task Check_NewerRelease_IsOffered_WithAGenericUserAgent()
    {
        var handler = new Handler(HttpStatusCode.OK, Release);
        var checker = new UpdateChecker(new HttpClient(handler), "putridparrot/KubePilot", "0.2.0");

        var update = await checker.CheckAsync();

        Assert.Equal(("0.3.0", "https://github.com/putridparrot/KubePilot/releases/tag/v0.3.0"), (update!.Version, update.Url));
        Assert.Equal("https://api.github.com/repos/putridparrot/KubePilot/releases/latest", handler.Request!.RequestUri!.ToString());
        Assert.Equal("KubePilot-update-check/1", handler.Request.Headers.UserAgent.ToString());
    }

    [Fact]
    public async Task Check_Current_OrNoReleases_OrBrokenReply_IsNull()
    {
        Assert.Null(await new UpdateChecker(new HttpClient(new Handler(HttpStatusCode.OK, Release)), "o/r", "0.3.0").CheckAsync());
        Assert.Null(await new UpdateChecker(new HttpClient(new Handler(HttpStatusCode.NotFound, "{}")), "o/r", "0.1.0").CheckAsync());
        Assert.Null(await new UpdateChecker(new HttpClient(new Handler(HttpStatusCode.OK, "not json")), "o/r", "0.1.0").CheckAsync());
    }
}
