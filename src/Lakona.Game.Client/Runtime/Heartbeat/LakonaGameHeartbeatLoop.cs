using System;
using System.Threading;
using System.Threading.Tasks;
using Lakona.Game.Abstractions;
using Lakona.Game.Abstractions.Sessions;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;

namespace Lakona.Game.Client
{
    internal sealed class LakonaGameHeartbeatLoop : IAsyncDisposable
    {
        private readonly RpcClientRuntime _rpcClient;
        private readonly RpcClientScheduler _scheduler;
        private readonly LakonaGameClientCore _core;
        private readonly TimeSpan _interval;
        private readonly TimeSpan _timeout;
        private int _started;
        private CancellationTokenSource? _cts;
        private Task? _loopTask;

        internal RpcClientRuntime Client => _rpcClient;

        public LakonaGameHeartbeatLoop(
            RpcClientRuntime rpcClient,
            LakonaGameClientCore core,
            TimeSpan interval,
            TimeSpan timeout)
        {
            _rpcClient = rpcClient ?? throw new ArgumentNullException(nameof(rpcClient));
            _core = core ?? throw new ArgumentNullException(nameof(core));
            _scheduler = rpcClient.Scheduler;
            _interval = interval;
            _timeout = timeout;
        }

        public void Start()
        {
            if (_interval <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(_interval),
                    _interval,
                    "Lakona game heartbeat interval must be greater than zero.");
            }

            if (_timeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(_timeout),
                    _timeout,
                    "Lakona game heartbeat timeout must be greater than zero.");
            }

            if (_timeout < _interval)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(_timeout),
                    _timeout,
                    "Lakona game heartbeat timeout must not be shorter than interval.");
            }

            if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
            {
                throw new InvalidOperationException("Lakona game heartbeat loop already started.");
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _loopTask = _scheduler.RunAsync(() => RunAsync(token));
        }

        internal async ValueTask SendOnceAsync(CancellationToken cancellationToken = default)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var timeout = _scheduler.CancelAfter(timeoutCts, _timeout);

            GameHeartbeatReply reply;
            try
            {
                var snapshot = _core.Snapshot;
                var requestPayload = LakonaInternalCodec.EncodeGameHeartbeatRequest(new GameHeartbeatRequest
                {
                    SessionId = snapshot.SessionId
                });
                using var responsePayload = await _rpcClient
                    .CallRawAsync(
                        GameHeartbeatRpcIds.ServiceId,
                        GameHeartbeatRpcIds.HeartbeatMethodId,
                        requestPayload,
                        timeoutCts.Token)
                    .ConfigureAwait(_scheduler.IsSingleThreaded);
                reply = LakonaInternalCodec.DecodeGameHeartbeatReply(responsePayload.Memory);
                if (reply.Status != GameHeartbeatStatus.Ok &&
                    reply.Status != GameHeartbeatStatus.StateLost &&
                    reply.Status != GameHeartbeatStatus.StateRefreshRequired &&
                    reply.Status != GameHeartbeatStatus.Terminated)
                    throw new InvalidOperationException("Unknown game heartbeat status.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _core.CompleteHeartbeat(_rpcClient, null, exception);
                return;
            }

            // A response can win the RPC cancellation race during replacement or shutdown.
            cancellationToken.ThrowIfCancellationRequested();
            _core.CompleteHeartbeat(_rpcClient, reply, null);
        }

        public async ValueTask DisposeAsync()
        {
            var cts = _cts;
            var loopTask = _loopTask;
            _cts = null;
            _loopTask = null;

            if (cts is null)
            {
                return;
            }

            try { cts.Cancel(); }
            finally
            {
                if (loopTask is not null)
                {
                    try { await loopTask.ConfigureAwait(_scheduler.IsSingleThreaded); }
                    catch { }
                }
                cts.Dispose();
            }
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    await _scheduler.DelayAsync(_interval, cancellationToken).ConfigureAwait(_scheduler.IsSingleThreaded);
                    await SendOnceAsync(cancellationToken).ConfigureAwait(_scheduler.IsSingleThreaded);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!cancellationToken.IsCancellationRequested) _core.CompleteHeartbeat(_rpcClient, null, error);
            }
        }
    }
}
