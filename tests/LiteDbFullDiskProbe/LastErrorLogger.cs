using Microsoft.Extensions.Logging;

namespace LiteDbFullDiskProbe;

/// <summary>Keeps the last logged exception: the edge buffer logs a failed write and does not throw it.</summary>
internal sealed class LastErrorLogger : ILoggerFactory, ILogger
{
    public Exception? LastError { get; set; }

    public ILogger CreateLogger(string categoryName) => this;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => LastError = exception ?? LastError;

    public bool IsEnabled(LogLevel logLevel) => true;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }
}
