using System;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lakona.Rpc
{
    // One adapter per logger. No delegates or extra allocations on the request path.
    // A provider failure cannot replace a result or report itself through the same provider.
    internal sealed class RpcDiagnosticLogger : ILogger
    {
        private readonly ILogger _inner;

        private RpcDiagnosticLogger(ILogger logger) => _inner = logger;

        internal static ILogger Create(ILoggerFactory? factory, string category)
        {
            try { return Wrap(factory?.CreateLogger(category)); }
            catch { return NullLogger.Instance; }
        }

        internal static ILogger Wrap(ILogger? logger) => logger switch
        {
            null => NullLogger.Instance,
            NullLogger or RpcDiagnosticLogger => logger,
            _ => new RpcDiagnosticLogger(logger)
        };

        public bool IsEnabled(LogLevel level)
        {
            try { return _inner.IsEnabled(level); }
            catch { return false; }
        }

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> formatter)
        {
            try { _inner.Log(level, id, state, error, formatter); }
            catch { }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            try { return _inner.BeginScope(state) is { } scope ? new Scope(scope) : null; }
            catch { return null; }
        }

        private sealed class Scope : IDisposable
        {
            private readonly IDisposable _scope;
            internal Scope(IDisposable scope) => _scope = scope;
            public void Dispose()
            {
                try { _scope.Dispose(); }
                catch { }
            }
        }
    }
}
