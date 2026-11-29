using KubeKeel.Logs;

namespace KubeKeel.Core.Tests;

public class LogLevelsTests
{
    [Theory]
    // klog / glog (Kubernetes components)
    [InlineData("E1129 10:00:00.123456       1 reflector.go:138] failed to list", LogLevel.Error)]
    [InlineData("W1129 10:00:00.123456       1 warnings.go:70] deprecated", LogLevel.Warning)]
    [InlineData("I1129 10:00:00.123456       1 main.go:12] starting", LogLevel.Info)]
    // .NET console logger
    [InlineData("fail: Microsoft.AspNetCore.Server.Kestrel[13]", LogLevel.Error)]
    [InlineData("warn: Microsoft.AspNetCore.DataProtection[35]", LogLevel.Warning)]
    [InlineData("info: Microsoft.Hosting.Lifetime[14]", LogLevel.Info)]
    [InlineData("dbug: App.Startup[0]", LogLevel.Debug)]
    [InlineData("crit: App[0]", LogLevel.Error)]
    // structured: JSON and logfmt
    [InlineData("""{"time":"2025-01-01T00:00:00Z","level":"error","msg":"db down"}""", LogLevel.Error)]
    [InlineData("""{"severity":"WARNING","message":"slow"}""", LogLevel.Warning)]
    [InlineData("""{"@t":"2025-01-01","@l":"Information","@m":"ok"}""", LogLevel.Info)]
    [InlineData("""{"msg":"started","level": "debug"}""", LogLevel.Debug)]
    [InlineData("ts=2025-01-01T00:00:00Z level=warn msg=\"retrying\"", LogLevel.Warning)]
    [InlineData("time=\"2025\" lvl=eror msg=x", LogLevel.Unknown)]
    // a level word near the start
    [InlineData("2025-01-01 00:00:00 ERROR [main] Connection refused", LogLevel.Error)]
    [InlineData("2025-01-01 00:00:00.123  WARN 1 --- [main] o.s.b.StartupInfoLogger", LogLevel.Warning)]
    [InlineData("[error] 7#7: *1 connect() failed", LogLevel.Error)]
    [InlineData("2025/01/01 00:00:00 [warn] 1#1: conflicting server name", LogLevel.Warning)]
    [InlineData("<Info> listening", LogLevel.Info)]
    [InlineData("panic: runtime error: index out of range", LogLevel.Unknown)]
    [InlineData("PANIC: runtime error", LogLevel.Error)]
    public void Detects_TheCommonFormats(string line, LogLevel expected) =>
        Assert.Equal(expected, LogLevels.Detect(line));

    [Theory]
    [InlineData("no error found, all good")]
    [InlineData("GET /healthz 200 3ms")]
    [InlineData("    at App.Program.Main(String[] args) in Program.cs:line 12")]
    [InlineData("an ordinary message that goes on for quite a while before it gets round to mentioning ERROR, past where loggers put it")]
    [InlineData("")]
    public void OrdinaryText_HasNoLevel(string line) =>
        Assert.Equal(LogLevel.Unknown, LogLevels.Detect(line));

    [Fact]
    public void LogLine_WorksOutItsLevel() =>
        Assert.Equal(LogLevel.Error, new LogLine(1, null, null, "ERROR boom", new LogTarget("ns", "p", "c")).Level);
}
