using KubeKeel.Logging;
using Microsoft.Extensions.Logging;

namespace KubeKeel.Services;

/// <summary>
/// Sends warnings and errors logged through ILogger (Blazor's unhandled component exceptions among them) to the
/// app's log file; KubeKeel's own categories from Information up.
/// </summary>
public sealed class AppLogProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel >= LogLevel.Warning || (logLevel == LogLevel.Information && category.StartsWith("KubeKeel", StringComparison.Ordinal));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            AppLog.Instance.Write(logLevel switch
            {
                LogLevel.Critical or LogLevel.Error => "ERROR",
                LogLevel.Warning => "WARN",
                _ => "INFO"
            }, category, formatter(state, exception), exception);
        }
    }
}
