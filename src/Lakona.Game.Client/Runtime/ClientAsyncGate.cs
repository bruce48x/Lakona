using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Lakona.Rpc.Core;

namespace Lakona.Game.Client
{
    // Some Mono versions complete a contended SemaphoreSlim.WaitAsync through a
    // thread-pool work item. On the player loop, hand off directly in FIFO order.
    internal sealed class ClientAsyncGate : IDisposable
    {
        private readonly SemaphoreSlim? _semaphore;
        private readonly LinkedList<TaskCompletionSource<bool>>? _waiters;
        private bool _held;

        internal ClientAsyncGate(RpcClientScheduler scheduler)
        {
            if (scheduler.IsSingleThreaded) _waiters = new LinkedList<TaskCompletionSource<bool>>();
            else _semaphore = new SemaphoreSlim(1, 1);
        }

        public Task WaitAsync(CancellationToken token = default)
        {
            if (_semaphore != null) return _semaphore.WaitAsync(token);
            if (token.IsCancellationRequested) return Task.FromCanceled(token);
            if (_held) return WaitOnLoopAsync(token);
            _held = true;
            return Task.CompletedTask;
        }

        private async Task WaitOnLoopAsync(CancellationToken token)
        {
            var waiter = new TaskCompletionSource<bool>();
            var node = _waiters!.AddLast(waiter);
            using var registration = token.Register(() =>
            {
                if (node.List == null) return;
                _waiters.Remove(node);
                waiter.TrySetCanceled(token);
            });
            await waiter.Task;
        }

        public void Release()
        {
            if (_semaphore != null) { _semaphore.Release(); return; }
            var first = _waiters!.First;
            if (first == null) { _held = false; return; }
            _waiters.RemoveFirst();
            first.Value.TrySetResult(true);
        }

        public void Dispose() => _semaphore?.Dispose();
    }
}
