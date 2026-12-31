using System.Collections.Concurrent;
using Lakona.Rpc.Server;

namespace Lakona.Game.Server.Sessions;

internal sealed partial class ClientNotificationCommandRouter
{
    private readonly ConcurrentDictionary<GameSessionKey, SessionQueue> _queues = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _lifetimeGate = new();
    private Task? _shutdownTask;
    private int _disposed;
    private int _pendingTotal;

    internal int QueueCount => _queues.Count;

    internal async ValueTask WaitForIdleAsync(
        GameSessionKey session,
        CancellationToken cancellationToken = default)
    {
        while (_queues.TryGetValue(session, out var queue))
        {
            Task? drain;
            lock (queue.Gate)
            {
                drain = queue.DrainTask;
            }

            if (drain is not null)
            {
                await drain.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public ValueTask DisposeAsync()
    {
        lock (_lifetimeGate) return new(_shutdownTask ??= ShutdownAsync());
    }

    private async Task ShutdownAsync()
    {
        Volatile.Write(ref _disposed, 1);
        try { await _shutdown.CancelAsync().ConfigureAwait(false); }
        finally
        {
            // Cancellation callbacks belong to the delivery implementation. Even
            // a faulted callback cannot release ownership of admitted items.
            try { await WaitForDrainsAsync().ConfigureAwait(false); }
            finally { _shutdown.Dispose(); }
        }
    }

    private ClientNotificationStatus EnqueueWorkItem(ClientNotificationWorkItem item)
    {
        if (Volatile.Read(ref _disposed) != 0) return ClientNotificationStatus.Failed;

        while (true)
        {
            var queue = _queues.GetOrAdd(
                item.Session, static (session, owner) => new SessionQueue(owner, session), this);
            ClientNotificationBackpressureReason reason;
            lock (queue.Gate)
            {
                if (queue.Retired) continue;
                if (Volatile.Read(ref _disposed) != 0)
                {
                    if (queue.DrainTask is null) Retire(queue);
                    return ClientNotificationStatus.Failed;
                }

                if (queue.PendingCount >= _capacityPerSession)
                    reason = ClientNotificationBackpressureReason.SessionCapacity;
                else if (Interlocked.Increment(ref _pendingTotal) > _totalCapacity)
                {
                    Interlocked.Decrement(ref _pendingTotal);
                    if (queue.DrainTask is null) Retire(queue);
                    reason = ClientNotificationBackpressureReason.ProcessCapacity;
                }
                else
                {
                    try
                    {
                        // The worker must take the same gate before it can run. Install
                        // the consumer before handing it ownership of this item.
                        queue.DrainTask ??= StartDrain(queue);
                        RpcResponsePublicationScope.Register((connection, ct) => AwaitPublicationAsync(item, connection, ct));
                        queue.Items.Enqueue(item);
                        queue.PendingCount++;
                        return ClientNotificationStatus.Accepted;
                    }
                    catch
                    {
                        Interlocked.Decrement(ref _pendingTotal);
                        item.Completion.TrySetResult(ClientNotificationStatus.Failed);
                        if (queue.DrainTask is null) Retire(queue);
                        throw;
                    }
                }
            }

            // Reentrant providers must not run under the queue gate.
            _diagnostics.ReportCapacity(reason, reason == ClientNotificationBackpressureReason.SessionCapacity
                ? _capacityPerSession : _totalCapacity);
            return ClientNotificationStatus.Backpressure;
        }
    }

    private static Task StartDrain(SessionQueue queue)
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            return QueueDrain(queue);
        }

        using (ExecutionContext.SuppressFlow())
        {
            return QueueDrain(queue);
        }
    }

    private static Task QueueDrain(SessionQueue queue) =>
        Task.Factory.StartNew(
                static state =>
                {
                    var queuedSession = (SessionQueue)state!;
                    return queuedSession.Owner.DrainAsync(queuedSession);
                },
                queue,
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default)
            .Unwrap();

    private async Task DrainAsync(SessionQueue queue)
    {
        try
        {
            while (true)
            {
                ClientNotificationWorkItem item;
                lock (queue.Gate)
                {
                    if (_shutdown.IsCancellationRequested || !queue.Items.TryDequeue(out item!))
                    {
                        // Observing an empty queue and retiring it are a single decision.
                        Retire(queue);
                        return;
                    }
                }

                await DeliverOneAsync(queue, item).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            // The in-flight delivery may have had side effects. Never retry it.
            // Close this queue before reporting the fault so no item is orphaned.
            lock (queue.Gate) Retire(queue);
            _diagnostics.LogFailure("background_drain", queue.Session, error);
        }
    }

    private async ValueTask DeliverOneAsync(SessionQueue queue, ClientNotificationWorkItem item)
    {
        var status = ClientNotificationStatus.Failed;
        Exception? failure = null;
        try
        {
            status = await item.DeliverAsync(this, _shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            // Host shutdown owns cancellation after admission.
            return;
        }
        catch (Exception error) { failure = error; }
        finally
        {
            lock (queue.Gate) Complete(queue, item, status);
        }

        if (failure is not null)
            _diagnostics.LogFailure("background_delivery", item.Session, failure);
        else if (status != ClientNotificationStatus.Accepted)
            _diagnostics.LogBackgroundStatus(status);
    }

    // The queue gate serializes every terminal transition with new admissions.
    private void Complete(SessionQueue queue, ClientNotificationWorkItem item, ClientNotificationStatus status)
    {
        try { item.Reservation?.Dispose(); }
        finally
        {
            queue.PendingCount--;
            Interlocked.Decrement(ref _pendingTotal);
            item.Completion.TrySetResult(status);
        }
    }

    private void Retire(SessionQueue queue)
    {
        queue.Retired = true;
        while (queue.Items.TryDequeue(out var pending))
            Complete(queue, pending, ClientNotificationStatus.Failed);

        ((ICollection<KeyValuePair<GameSessionKey, SessionQueue>>)_queues)
            .Remove(new KeyValuePair<GameSessionKey, SessionQueue>(queue.Session, queue));
    }

    private async Task WaitForDrainsAsync()
    {
        var drains = _queues.Values
            .Select(queue =>
            {
                lock (queue.Gate)
                {
                    return queue.DrainTask;
                }
            })
            .OfType<Task>()
            .ToArray();

        if (drains.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(drains).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
    }

    private sealed class SessionQueue
    {
        public SessionQueue(ClientNotificationCommandRouter owner, GameSessionKey session)
        {
            Owner = owner;
            Session = session;
        }

        public ClientNotificationCommandRouter Owner { get; }

        public GameSessionKey Session { get; }

        public object Gate { get; } = new();

        public Queue<ClientNotificationWorkItem> Items { get; } = new();

        public Task? DrainTask { get; set; }

        public int PendingCount { get; set; }

        public bool Retired { get; set; }
    }
}
