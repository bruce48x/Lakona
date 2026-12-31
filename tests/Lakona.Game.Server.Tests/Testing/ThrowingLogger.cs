using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Tests.Testing;

internal sealed class ThrowingLogger<T>(LogLevel level) : ILogger<T>
{
    private int attempts;
    public int Attempts => Volatile.Read(ref attempts);
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel == level;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
        Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        Interlocked.Increment(ref attempts);
        throw new InvalidOperationException("Injected logger failure.");
    }
}
