using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Hotfix.Tests;

internal sealed class ThrowingHotfixLogger : ILoggerProvider, ILogger
{
    public Func<string, bool>? ShouldFail { get; set; }
    private int failures;
    public int Failures => Volatile.Read(ref failures);

    public ILogger CreateLogger(string categoryName) => this;
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (ShouldFail?.Invoke(formatter(state, exception)) != true) return;
        Interlocked.Increment(ref failures);
        throw new IOException("Injected Hotfix diagnostic failure.");
    }
}
