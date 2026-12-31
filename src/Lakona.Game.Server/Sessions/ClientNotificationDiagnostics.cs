using System.Diagnostics.Metrics;
using Lakona.Game.Server.Observability;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Sessions;

internal sealed class ClientNotificationDiagnostics(ILogger? logger, TimeProvider? timeProvider)
{
    private static readonly Meter Meter = new(
        LakonaGameServerTelemetry.SessionMeterName,
        typeof(ClientNotificationDiagnostics).Assembly.GetName().Version?.ToString());
    private static readonly Counter<long>? BackpressureCounter = CreateCounter("lakona.game.notification.backpressure");
    private static readonly Counter<long>? SendFailures = CreateCounter("lakona.game.notification.send_failure");

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private long _nextWarningAt;

    private static Counter<long>? CreateCounter(string name)
    {
        try { return Meter.CreateCounter<long>(name); }
        catch { return null; }
    }

    internal void LogFailure(string stage, GameSessionKey session, Exception exception,
        int? serviceId = null, int? methodId = null) => DiagnosticSink.Write(() =>
    {
        if (logger?.IsEnabled(LogLevel.Warning) != true) return;
        // One window per owning boundary, across all sessions. Do not retain
        // exception data: serializer messages and stacks can contain payloads.
        var now = _clock.GetTimestamp();
        var next = Volatile.Read(ref _nextWarningAt);
        if (now < next || Interlocked.CompareExchange(
                ref _nextWarningAt, now + 30 * _clock.TimestampFrequency, next) != next)
            return;

        logger.LogWarning(
            "Client notification failed. Stage={Stage} SessionId={SessionId} ServiceId={ServiceId} MethodId={MethodId} ExceptionType={ExceptionType}. Further failure warnings at this boundary suppressed for 30 seconds.",
            stage, session.SessionId, serviceId, methodId, exception.GetType().FullName);
    });

    internal void LogBackgroundStatus(ClientNotificationStatus status) =>
        DiagnosticSink.Write(() => logger?.LogDebug(
            "Background client notification delivery completed with status {Status}.", status));

    internal void ReportCapacity(ClientNotificationBackpressureReason reason, int capacity)
    {
        RecordBackpressure(reason);
        DiagnosticSink.Write(() =>
        {
            if (reason == ClientNotificationBackpressureReason.SessionCapacity)
                logger?.LogWarning("Client notification admission rejected because the per-session queue reached its capacity of {Capacity}.", capacity);
            else
                logger?.LogWarning("Client notification admission rejected because the process queue reached its total capacity of {Capacity}.", capacity);
        });
    }

    internal static void RecordSendFailure() => DiagnosticSink.Write(static () => SendFailures?.Add(1));

    internal static void RecordBackpressure(ClientNotificationBackpressureReason reason)
    {
        var name = reason switch
        {
            ClientNotificationBackpressureReason.SessionCapacity => "session_capacity",
            ClientNotificationBackpressureReason.ProcessCapacity => "process_capacity",
            ClientNotificationBackpressureReason.BatchBytes => "batch_bytes",
            ClientNotificationBackpressureReason.PendingBytes => "pending_bytes",
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null)
        };
        DiagnosticSink.Write(name, static value =>
            BackpressureCounter?.Add(1, new KeyValuePair<string, object?>("lakona.game.notification.reason", value)));
    }
}

internal enum ClientNotificationBackpressureReason
{
    SessionCapacity,
    ProcessCapacity,
    BatchBytes,
    PendingBytes
}
