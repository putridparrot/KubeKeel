using System.Net;
using KubeKeel.Api;
using KubeKeel.Logs;

namespace KubeKeel.Core.Tests;

public class LogSessionTests
{
    private static readonly LogTarget Web = new("shop", "web-1", "app");
    private static readonly LogTarget Sidecar = new("shop", "web-1", "proxy");

    private static LogSession Create(FakeKubeApi api, int capacity = 1000) =>
        new(() => api, capacity, backoff: _ => TimeSpan.FromMilliseconds(10), reconnectDelay: TimeSpan.FromMilliseconds(10));

    private static string Line(int second, string text, int nanos = 0) =>
        $"2025-01-01T00:00:{second:00}.{nanos:000000000}Z {text}";

    private static string[] Texts(LogSession session) => session.Snapshot().Select(l => l.Text).ToArray();

    [Fact]
    public async Task StreamsLinesWithTimestampsStripped()
    {
        var api = new FakeKubeApi();
        await using var session = Create(api);

        session.SetTargets([Web], new LogOptions());
        var stream = await api.NextStreamAsync();
        stream.Send(Line(1, "starting"), Line(2, "listening on :8080"));

        await Eventually.TrueAsync(() => session.Snapshot().Count == 2);
        var lines = session.Snapshot();
        Assert.Equal(["starting", "listening on :8080"], lines.Select(l => l.Text));
        Assert.Equal(new DateTimeOffset(2025, 1, 1, 0, 0, 2, TimeSpan.Zero), lines[1].Timestamp);
        Assert.Equal(Web, lines[0].Source);
        Assert.Equal(LogStreamState.Streaming, session.Statuses[Web].State);
    }

    [Fact]
    public void BuildPath_FollowsWithTailInitially_AndUsesSinceTimeOnReconnect()
    {
        var options = new LogOptions { TailLines = 200 };

        Assert.Equal("/api/v1/namespaces/shop/pods/web-1/log?timestamps=true&container=app&follow=true&tailLines=200",
            LogSession.BuildPath(Web, options));
        Assert.Equal("/api/v1/namespaces/shop/pods/web-1/log?timestamps=true&container=app&follow=true&sinceTime=2025-01-01T00%3A00%3A05Z",
            LogSession.BuildPath(Web, options, new DateTimeOffset(2025, 1, 1, 0, 0, 5, 500, TimeSpan.Zero)));
        Assert.Equal("/api/v1/namespaces/shop/pods/web-1/log?timestamps=true&container=app&previous=true&tailLines=500",
            LogSession.BuildPath(Web, new LogOptions { Previous = true }));
    }

    [Fact]
    public void BuildPath_NewLinesOnly_FollowsWithoutHistory()
    {
        Assert.Equal("/api/v1/namespaces/shop/pods/web-1/log?timestamps=true&container=app&follow=true&tailLines=0",
            LogSession.BuildPath(Web, new LogOptions { TailLines = 0 }));
    }

    [Fact]
    public void BuildPath_TimeRange_UsesSinceSecondsInitially_AndSinceTimeOnReconnect()
    {
        var options = new LogOptions { TailLines = 100, SinceSeconds = 900 };

        Assert.Equal("/api/v1/namespaces/shop/pods/web-1/log?timestamps=true&container=app&follow=true&sinceSeconds=900",
            LogSession.BuildPath(Web, options));
        Assert.Equal("/api/v1/namespaces/shop/pods/web-1/log?timestamps=true&container=app&follow=true&sinceTime=2025-01-01T00%3A00%3A05Z",
            LogSession.BuildPath(Web, options, new DateTimeOffset(2025, 1, 1, 0, 0, 5, TimeSpan.Zero)));
    }

    [Fact]
    public async Task EndedStream_ReconnectsFromLastTimestamp_WithoutDuplicates()
    {
        var api = new FakeKubeApi();
        await using var session = Create(api);
        session.SetTargets([Web], new LogOptions());

        var first = await api.NextStreamAsync();
        first.Send(Line(1, "a"), Line(5, "b", 100), Line(5, "c", 200));
        await Eventually.TrueAsync(() => session.Snapshot().Count == 3);
        first.End(); // container restarted

        var second = await api.NextStreamAsync();
        Assert.Contains("sinceTime=2025-01-01T00%3A00%3A05Z", second.Path);

        // the server resends everything from second 5: b (older than c) and c (same as last) are skipped
        second.Send(Line(5, "b", 100), Line(5, "c", 200), Line(5, "d", 200), Line(6, "e"));

        await Eventually.TrueAsync(() => session.Snapshot().Count == 5);
        Assert.Equal(["a", "b", "c", "d", "e"], Texts(session));
    }

    [Fact]
    public async Task FailedStream_IsRetriedAndReportsTheError()
    {
        var opens = 0;
        var api = new FakeKubeApi
        {
            OnStreamOpen = _ => ++opens == 1
                ? new KubeApiException(HttpStatusCode.BadRequest, "container \"app\" in pod \"web-1\" is waiting to start: ContainerCreating")
                : null
        };
        await using var session = Create(api);

        session.SetTargets([Web], new LogOptions());
        var stream = await api.NextStreamAsync();
        stream.Send(Line(1, "up"));

        await Eventually.TrueAsync(() => session.Snapshot().Count == 1);
        Assert.Equal(2, api.Streams.Count);
    }

    [Fact]
    public async Task FailedStream_StatusCarriesTheMessage()
    {
        var api = new FakeKubeApi { OnStreamOpen = _ => new KubeApiException(HttpStatusCode.BadRequest, "waiting to start") };
        await using var session = new LogSession(() => api, backoff: _ => TimeSpan.FromSeconds(30));

        session.SetTargets([Web], new LogOptions());

        await Eventually.TrueAsync(() => session.Statuses[Web].State == LogStreamState.Retrying);
        Assert.Equal("waiting to start", session.Statuses[Web].Message);
    }

    [Fact]
    public async Task Previous_IsNotFollowedAndEndsOnError()
    {
        var api = new FakeKubeApi { OnStreamOpen = _ => new KubeApiException(HttpStatusCode.BadRequest, "previous terminated container not found") };
        await using var session = Create(api);

        session.SetTargets([Web], new LogOptions { Previous = true });

        await Eventually.TrueAsync(() => session.Statuses[Web].State == LogStreamState.Ended);
        Assert.Contains("previous terminated container not found", session.Statuses[Web].Message);
        Assert.Single(api.Streams);
        Assert.Contains("previous=true", api.Streams.Single());
        Assert.DoesNotContain("follow=true", api.Streams.Single());
    }

    [Fact]
    public async Task NotFollowing_EndsWhenTheStreamEnds()
    {
        var api = new FakeKubeApi();
        await using var session = Create(api);

        session.SetTargets([Web], new LogOptions { Follow = false });
        var stream = await api.NextStreamAsync();
        stream.Send(Line(1, "only"));
        stream.End();

        await Eventually.TrueAsync(() => session.Statuses[Web].State == LogStreamState.Ended);
        Assert.Single(api.Streams);
    }

    [Fact]
    public async Task MultipleTargets_AreMergedInTimestampOrder()
    {
        var api = new FakeKubeApi();
        await using var session = Create(api);
        session.SetTargets([Web, Sidecar], new LogOptions());
        var streams = new[] { await api.NextStreamAsync(), await api.NextStreamAsync() };
        var app = streams.Single(s => s.Path.Contains("container=app"));
        var proxy = streams.Single(s => s.Path.Contains("container=proxy"));

        app.Send(Line(1, "app-1"), Line(3, "app-3"));
        await Eventually.TrueAsync(() => session.Snapshot().Count == 2);
        proxy.Send(Line(2, "proxy-2"), Line(4, "proxy-4")); // arrives later, but proxy-2 belongs in the middle

        await Eventually.TrueAsync(() => session.Snapshot().Count == 4);
        Assert.Equal(["app-1", "proxy-2", "app-3", "proxy-4"], Texts(session));
        Assert.Equal(Sidecar, session.Snapshot()[1].Source);
    }

    [Fact]
    public async Task SetTargets_StopsRemovedTargetsAndKeepsTheirLines()
    {
        var api = new FakeKubeApi();
        await using var session = Create(api);
        session.SetTargets([Web, Sidecar], new LogOptions());
        var streams = new[] { await api.NextStreamAsync(), await api.NextStreamAsync() };
        foreach (var s in streams)
        {
            s.Send(Line(1, s.Path.Contains("container=app") ? "from-app" : "from-proxy"));
        }

        await Eventually.TrueAsync(() => session.Snapshot().Count == 2);

        session.SetTargets([Web], new LogOptions());

        Assert.Equal([Web], session.Statuses.Keys);
        Assert.Equal(2, session.Snapshot().Count);
        Assert.Equal(2, api.Streams.Count); // Web's stream was kept, not reopened
    }

    [Fact]
    public async Task ChangingOptions_ClearsAndReopens()
    {
        var api = new FakeKubeApi();
        await using var session = Create(api);
        session.SetTargets([Web], new LogOptions());
        var first = await api.NextStreamAsync();
        first.Send(Line(1, "current"));
        await Eventually.TrueAsync(() => session.Snapshot().Count == 1);

        session.SetTargets([Web], new LogOptions { Previous = true });
        var second = await api.NextStreamAsync();
        second.Send(Line(0, "before the crash"));

        await Eventually.TrueAsync(() => session.Snapshot().Count == 1 && session.Snapshot()[0].Text == "before the crash");
        Assert.Contains("previous=true", second.Path);
    }

    [Fact]
    public async Task Capacity_DropsTheOldestLines()
    {
        var api = new FakeKubeApi();
        await using var session = Create(api, capacity: 3);
        session.SetTargets([Web], new LogOptions());
        var stream = await api.NextStreamAsync();

        stream.Send(Line(1, "1"), Line(2, "2"), Line(3, "3"), Line(4, "4"), Line(5, "5"));

        await Eventually.TrueAsync(() => session.Snapshot().LastOrDefault()?.Text == "5");
        Assert.Equal(["3", "4", "5"], Texts(session));
        Assert.True(session.Truncated);
    }

    [Fact]
    public async Task LinesWithoutTimestamps_AreKeptInArrivalOrder()
    {
        var api = new FakeKubeApi();
        await using var session = Create(api);
        session.SetTargets([Web], new LogOptions());
        var stream = await api.NextStreamAsync();

        stream.Send("plain one", "plain two");

        await Eventually.TrueAsync(() => session.Snapshot().Count == 2);
        Assert.Equal(["plain one", "plain two"], Texts(session));
        Assert.Null(session.Snapshot()[0].Timestamp);
    }

    [Theory]
    [InlineData("2025-01-02T03:04:05.123456789Z hello world", "hello world", true)]
    [InlineData("2025-01-02T03:04:05Z hello", "hello", true)]
    [InlineData("2025-01-02T03:04:05.123Z ", "", true)]
    [InlineData("no timestamp here", "no timestamp here", false)]
    [InlineData("", "", false)]
    public void Parser_SplitsTimestampFromText(string raw, string text, bool hasTimestamp)
    {
        var (timestamp, timestampText, parsedText) = LogLineParser.Parse(raw);

        Assert.Equal(text, parsedText);
        Assert.Equal(hasTimestamp, timestamp is not null);
        Assert.Equal(hasTimestamp, timestampText is not null);
    }

    [Fact]
    public void Parser_KeepsSubMillisecondPrecision()
    {
        var (a, _, _) = LogLineParser.Parse("2025-01-02T03:04:05.000000100Z x");
        var (b, _, _) = LogLineParser.Parse("2025-01-02T03:04:05.000000200Z x");

        Assert.True(a < b);
    }
}
