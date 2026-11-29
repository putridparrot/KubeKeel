using KubeKeel.Logs;

namespace KubeKeel.Core.Tests;

public class LogStructureTests
{
    [Fact]
    public void JsonLine_GivesItsFields_FlattenedAndItsMessage()
    {
        var log = StructuredLog.TryParse("""{"level":"error","msg":"db down","http":{"status":503,"path":"/orders"},"retry":true}""");

        Assert.NotNull(log);
        Assert.Equal("db down", log.Message);
        Assert.Equal(["level", "msg", "http.status", "http.path", "retry"], log.Fields.Select(f => f.Key));
        Assert.Equal("503", log["HTTP.Status"]); // keys ignore case
        Assert.Equal("true", log["retry"]);
        Assert.Null(log["missing"]);
    }

    [Theory]
    [InlineData("""{"message":"from message"}""", "from message")]
    [InlineData("""{"@t":"2025","@mt":"Order {Id} placed","Id":4}""", "Order {Id} placed")]
    [InlineData("""{"log":"docker json-file\n","stream":"stdout"}""", "docker json-file\n")]
    [InlineData("""{"level":"info","count":3}""", null)]
    public void Message_ComesFromTheUsualFields(string line, string? expected) =>
        Assert.Equal(expected, StructuredLog.TryParse(line)!.Message);

    [Theory]
    [InlineData("plain text")]
    [InlineData("{not json")]
    [InlineData("{\"broken\": }")]
    [InlineData("[1,2,3]")]
    [InlineData("")]
    public void NonJson_IsNotStructured(string line) => Assert.Null(StructuredLog.TryParse(line));

    [Fact]
    public void LogLine_ParsesItsJsonOnce_AndOnlyWhenAsked()
    {
        var line = new LogLine(1, null, null, """{"msg":"hi"}""", new LogTarget("ns", "p", "c"));
        var copy = line with { };

        Assert.Equal(line, copy);
        Assert.Same(line.Structured, line.Structured);
        Assert.Equal(line, copy); // parsing doesn't change equality
    }

    [Theory]
    [InlineData("status>=500", true)]
    [InlineData("status>503", false)]
    [InlineData("status=503", true)]
    [InlineData("status!=200", true)]
    [InlineData("level=ERROR", true)]   // ignores case
    [InlineData("http.path~ORD", true)] // contains
    [InlineData("user=bob", false)]     // no such field
    [InlineData("traceId=\"abc-1\"", true)]
    public void FieldQuery_Matches(string text, bool expected)
    {
        var log = StructuredLog.TryParse("""{"level":"error","status":503,"http":{"path":"/orders"},"traceId":"abc-1"}""");

        Assert.True(LogFieldQuery.TryParse(text, out var query));
        Assert.Equal(expected, query.Matches(log));
    }

    [Theory]
    [InlineData("connection refused")]
    [InlineData("a = b")]  // spaces: an ordinary search
    [InlineData("=5")]
    [InlineData("status=")]
    public void OrdinaryText_IsNotAFieldQuery(string text) => Assert.False(LogFieldQuery.TryParse(text, out _));

    [Fact]
    public void FieldQuery_OnAPlainLine_DoesNotMatch()
    {
        Assert.True(LogFieldQuery.TryParse("status=500", out var query));
        Assert.False(query.Matches(StructuredLog.TryParse("status=500 plain text")));
    }

    [Theory]
    [InlineData("\tat com.shop.Cart.add(Cart.java:42)", true)]
    [InlineData("   at Shop.Orders.Place() in Orders.cs:line 12", true)]
    [InlineData("Caused by: java.io.IOException: disk full", true)]
    [InlineData("java.lang.IllegalStateException: boom", true)]
    [InlineData("ValueError: bad input", true)]
    [InlineData("Traceback (most recent call last):", true)]
    [InlineData("KeyboardInterrupt", true)]
    [InlineData("    ERROR an indented line with its own level", false)]
    [InlineData("GET /orders 200", false)]
    [InlineData("Errors were found in 3 files", false)]
    [InlineData("", false)]
    public void Continuation_IsRecognised(string text, bool expected) =>
        Assert.Equal(expected, LogContinuation.IsContinuation(text));
}
