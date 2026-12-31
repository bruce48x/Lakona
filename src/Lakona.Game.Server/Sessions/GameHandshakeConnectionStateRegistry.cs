using System.Collections.Concurrent;
using Lakona.Game.Server.Timing;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Sessions;

internal sealed class GameHandshakeConnectionStateRegistry(TimeProvider? clock = null)
{
    private readonly ConcurrentDictionary<string, GameHandshakeConnectionLease> connections =
        new(StringComparer.Ordinal);

    public bool IsComplete(string connectionId)
    {
        return connections.TryGetValue(connectionId, out var state) && state.IsComplete;
    }

    public bool MarkComplete(string connectionId)
    {
        return connections.TryGetValue(connectionId, out var state) && state.MarkComplete();
    }

    public bool TryClose(string connectionId)
    {
        return connections.TryGetValue(connectionId, out var state) && state.TryClose();
    }

    public GameHandshakeConnectionLease RegisterPending(
        string connectionId,
        TimeSpan timeout,
        SemaphoreSlim pendingHandshakes,
        ILogger logger)
    {
        GameHandshakeConnectionLease lease;
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
            lease = new GameHandshakeConnectionLease(
                this,
                connectionId,
                pendingHandshakes,
                logger,
                clock ?? TimeProvider.System,
                timeout);
        }
        catch
        {
            pendingHandshakes.Release();
            throw;
        }

        try
        {
            if (!connections.TryAdd(connectionId, lease))
                throw new InvalidOperationException($"Connection '{connectionId}' is already registered for game handshake.");
            lease.StartDeadline();
            return lease;
        }
        catch
        {
            lease.DisposeUnregistered();
            throw;
        }
    }

    internal void Remove(string connectionId, GameHandshakeConnectionLease lease)
    {
        connections.TryRemove(new KeyValuePair<string, GameHandshakeConnectionLease>(connectionId, lease));
    }
}

internal sealed class GameHandshakeConnectionLease : IAsyncDisposable
{
    private enum Phase { Pending, Complete, TimedOut, Closed }

    private readonly object _gate = new();
    private readonly GameHandshakeConnectionStateRegistry _owner;
    private readonly string _connectionId;
    private readonly SemaphoreSlim _pendingHandshakes;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly MonotonicDeadline _deadline;
    private readonly CancellationTokenSource _deadlineCancellation = new();
    private readonly CancellationTokenSource _sessionCancellation = new();
    private Task _deadlineTask = Task.CompletedTask;
    private Task? _deadlineCallbacks;
    private Task? _sessionCallbacks;
    private Task? _disposal;
    private volatile Phase _state;

    public GameHandshakeConnectionLease(
        GameHandshakeConnectionStateRegistry owner,
        string connectionId,
        SemaphoreSlim pendingHandshakes,
        ILogger logger,
        TimeProvider clock,
        TimeSpan timeout)
    {
        _owner = owner;
        _connectionId = connectionId;
        _pendingHandshakes = pendingHandshakes;
        _logger = logger;
        _clock = clock;
        _deadline = new MonotonicDeadline(clock, timeout);
    }

    public bool IsComplete => _state == Phase.Complete;

    public CancellationToken SessionCancellation => _sessionCancellation.Token;

    public void StartDeadline()
    {
        // Arm synchronously. A timer creation failure must roll back registration
        // before the admission gate can hand the Session to the RPC host.
        var first = Task.Delay(_deadline.NextDelay, _clock, _deadlineCancellation.Token);
        _deadlineTask = MonitorDeadlineAsync(first);
    }

    public bool MarkComplete()
    {
        lock (_gate)
        {
            if (_state != Phase.Pending)
                return _state == Phase.Complete;

            // A busy scheduler can delay the timer callback past the actual deadline.
            if (_deadline.Remaining == TimeSpan.Zero)
            {
                Close(Phase.TimedOut);
                return false;
            }

            _state = Phase.Complete;
            _pendingHandshakes.Release();
            _deadlineCallbacks = _deadlineCancellation.CancelAsync();
            return true;
        }
    }

    internal bool TryClose()
    {
        lock (_gate) return Close(Phase.Closed);
    }

    // Called under _gate. CancelAsync publishes cancellation immediately and
    // runs user callbacks outside this transition. Disposal joins those callbacks.
    private bool Close(Phase terminal)
    {
        if (_state is Phase.Closed or Phase.TimedOut)
            return false;

        var pending = _state == Phase.Pending;
        _state = terminal;
        _owner.Remove(_connectionId, this);
        if (pending) _pendingHandshakes.Release();
        _sessionCallbacks = _sessionCancellation.CancelAsync();
        _deadlineCallbacks ??= _deadlineCancellation.CancelAsync();
        return true;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            Close(Phase.Closed);
            return new ValueTask(_disposal ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        var cleanup = Task.WhenAll(_deadlineTask, _deadlineCallbacks!, _sessionCallbacks!);
        try
        {
            await cleanup.ConfigureAwait(false);
        }
        catch when (cleanup.Exception is { InnerExceptions.Count: > 1 } failures)
        {
            throw failures.Flatten();
        }
        finally
        {
            _deadlineCancellation.Dispose();
            _sessionCancellation.Dispose();
        }
    }

    internal void DisposeUnregistered()
    {
        // The first timer failed to start or the id was already in use.
        // No token has been handed out and no monitor is running.
        TryClose();
        _deadlineCancellation.Dispose();
        _sessionCancellation.Dispose();
    }

    private async Task MonitorDeadlineAsync(Task first)
    {
        try
        {
            await first.ConfigureAwait(false);
            while (true)
            {
                var next = _deadline.NextDelay;
                if (next == TimeSpan.Zero) break;
                await Task.Delay(next, _clock, _deadlineCancellation.Token).ConfigureAwait(false);
            }

            lock (_gate)
            {
                if (_state == Phase.Pending) Close(Phase.TimedOut);
            }
        }
        catch (OperationCanceledException) when (_deadlineCancellation.IsCancellationRequested)
        {
        }
        catch
        {
            // A failed rearm must not strand a connection without a deadline.
            lock (_gate)
            {
                if (_state == Phase.Pending) Close(Phase.Closed);
            }
            throw;
        }

        if (_state == Phase.TimedOut)
            _logger.LogWarning("Game handshake timed out for RPC connection {ConnectionId}.", _connectionId);
    }
}
