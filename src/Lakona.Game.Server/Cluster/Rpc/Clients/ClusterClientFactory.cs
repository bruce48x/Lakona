using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Lakona.Game.Cluster;
using Lakona.Rpc.Client;
using Lakona.Rpc.Core;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Cluster.Rpc
{
    internal sealed class ClusterClientFactory : IClusterClientFactory, IDisposable, IAsyncDisposable
    {
        private readonly ConcurrentDictionary<ClientKey, ClientEntry> _clients =
            new ConcurrentDictionary<ClientKey, ClientEntry>();
        private readonly object _lifecycleGate = new();
        // Evicted clients remain owned until their queued responses and transport cleanup finish.
        private readonly HashSet<ClientEntry> _ownedClients = new();
        private readonly ClusterRpcChannel _channel;
        private readonly IRpcSerializer _serializer;
        private readonly ClusterClientFactoryOptions _options;
        private readonly ILoggerFactory? _loggerFactory;
        private readonly RpcPayloadLoggingOptions _payloadLogging;
        private readonly CancellationTokenSource _shutdown = new();
        private volatile Task? _disposal;

        public ClusterClientFactory(
            ClusterRpcChannel channel,
            ClusterClientFactoryOptions? options = null,
            ILoggerFactory? loggerFactory = null,
            RpcPayloadLoggingOptions? payloadLogging = null)
        {
            _channel = channel ?? throw new ArgumentNullException(nameof(channel));
            _serializer = channel.Serializer;
            _options = options ?? new ClusterClientFactoryOptions();
            _loggerFactory = loggerFactory;
            _payloadLogging = payloadLogging ?? new RpcPayloadLoggingOptions();
        }

        internal int OwnedConnectionCount
        {
            get { lock (_lifecycleGate) return _ownedClients.Count; }
        }

        public async ValueTask<IRpcClient> GetClientAsync(
            RouteLocation target,
            CancellationToken cancellationToken = default)
        {
            if (target is null)
            {
                throw new ArgumentNullException(nameof(target));
            }

            return await GetClientCoreAsync(target.Endpoint, ClientKey.From(target), cancellationToken)
                .ConfigureAwait(false);
        }

        public async ValueTask<IRpcClient> GetClientAsync(
            NodeEndpoint contact,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(contact);
            return await GetClientCoreAsync(contact, ClientKey.From(contact), cancellationToken)
                .ConfigureAwait(false);
        }

        private async ValueTask<IRpcClient> GetClientCoreAsync(
            NodeEndpoint endpoint,
            ClientKey key,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ClientEntry selected;
                Task<RpcClientRuntime> runtimeTask;
                lock (_lifecycleGate)
                {
                    ObjectDisposedException.ThrowIf(_disposal is not null, this);
                    if (!_clients.TryGetValue(key, out selected!))
                    {
                        selected = CreateEntry(endpoint, key);
                        _clients[key] = selected;
                    }
                    _ownedClients.Add(selected);
                    runtimeTask = selected.RuntimeTask;
                }
                var runtime = await runtimeTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (!_clients.TryGetValue(key, out var cached) || !ReferenceEquals(cached, selected))
                {
                    continue;
                }

                // State notifications are asynchronous; do not depend on delivery to stop reuse.
                if (runtime.ConnectionState != RpcClientConnectionState.Connected)
                {
                    RemoveCached(key, selected);
                    continue;
                }

                // Different incarnations can overlap during directory handoff. Only the
                // connection's own termination (or factory shutdown) ends its lifetime.
                return runtime;
            }
        }

        // Keep captured state out of the lookup method: even a lambda inside its
        // miss branch can allocate a display class on the cache-hit path.
        private ClientEntry CreateEntry(NodeEndpoint endpoint, ClientKey key) =>
            new ClientEntry(entry => ConnectAsync(endpoint, key, entry));

        private async Task<RpcClientRuntime> ConnectAsync(
            NodeEndpoint endpoint,
            ClientKey key,
            ClientEntry entry)
        {
            IAsyncDisposable? owner = null;
            try
            {
                using var timeout = CreateConnectTimeout(_shutdown.Token);
                var effectiveToken = timeout?.Token ?? _shutdown.Token;
                var transport = await _channel.ConnectAsync(endpoint, effectiveToken).ConfigureAwait(false);
                owner = transport;
                var runtime = new RpcClientRuntime(new RpcClientOptions(transport, _serializer)
                {
                    KeepAlive = _options.KeepAlive,
                    LoggerFactory = _loggerFactory,
                    PayloadLogging = _payloadLogging
                });
                // Constructor success transfers ownership, including failures during StartAsync.
                owner = runtime;
                runtime.ConnectionStateChanged += change =>
                {
                    if (change.CurrentState is RpcClientConnectionState.Stopped or RpcClientConnectionState.Disposed)
                    {
                        RemoveCached(key, entry);
                    }
                };
                runtime.Disconnected += reason =>
                {
                    RemoveCached(key, entry);
                    _ = DisposeDisconnectedAsync(entry, runtime);
                };
                await runtime.StartAsync(effectiveToken).ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(_disposal is not null, this);

                return runtime;
            }
            catch (Exception error)
            {
                if (owner is not null)
                    await ClusterConnectionCleanup.AfterFailureAsync(owner, error).ConfigureAwait(false);
                // The attempt, not its waiters, owns terminal cache eviction.
                // A disconnected runtime may already have a replacement.
                RemoveCached(key, entry);
                ReleaseOwnership(entry);
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            TaskCompletionSource completion;
            ClientEntry[] clients;
            lock (_lifecycleGate)
            {
                if (_disposal is not null) return new ValueTask(_disposal);
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposal = completion.Task;
                clients = new ClientEntry[_ownedClients.Count];
                _ownedClients.CopyTo(clients);
                _clients.Clear();
            }

            // Publish the one terminal result before cancellation or transport callbacks run.
            _ = CompleteDisposalAsync(clients, completion);
            return new ValueTask(completion.Task);
        }

        private async Task CompleteDisposalAsync(ClientEntry[] clients, TaskCompletionSource completion)
        {
            var failures = new List<Exception>();
            try
            {
                // Initiate every cleanup before waiting. A blocked connector or a
                // pending response drain must not delay cancellation of other clients.
                Task cancellation;
                try { cancellation = _shutdown.CancelAsync(); }
                catch (Exception error) { cancellation = Task.FromException(error); }
                var cleanups = new Task[clients.Length];
                for (var i = 0; i < clients.Length; i++)
                    cleanups[i] = DisposeWhenReadyAsync(clients[i]);

                await ObserveAsync(cancellation).ConfigureAwait(false);
                foreach (var cleanup in cleanups)
                    await ObserveAsync(cleanup).ConfigureAwait(false);
            }
            catch (Exception error) { failures.Add(error); }
            finally
            {
                try { _shutdown.Dispose(); }
                catch (Exception error) { failures.Add(error); }
            }

            if (failures.Count == 0) completion.TrySetResult();
            else completion.TrySetException(failures.Count == 1
                ? failures[0]
                : new AggregateException("Cluster client shutdown failed.", failures));

            async Task ObserveAsync(Task operation)
            {
                try { await operation.ConfigureAwait(false); }
                catch (Exception error) { failures.Add(error); }
            }
        }

        public void Dispose()
        {
            DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        private void RemoveCached(ClientKey key, ClientEntry entry)
        {
            ((ICollection<KeyValuePair<ClientKey, ClientEntry>>)_clients)
                .Remove(new KeyValuePair<ClientKey, ClientEntry>(key, entry));
        }

        private async Task DisposeDisconnectedAsync(ClientEntry entry, RpcClientRuntime runtime)
        {
            try
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                // An independent disconnect may finish before shutdown takes a snapshot.
                try
                {
                    _loggerFactory?.CreateLogger<ClusterClientFactory>()
                        .LogError(error, "Disconnected cluster client cleanup failed.");
                }
                catch (Exception) { }
            }
            finally
            {
                ReleaseOwnership(entry);
            }
        }

        private async Task DisposeWhenReadyAsync(ClientEntry entry)
        {
            try
            {
                RpcClientRuntime runtime;
                try { runtime = await entry.RuntimeTask.ConfigureAwait(false); }
                catch (Exception)
                {
                    // Startup already cleaned its owner and reports the connection error to its waiters.
                    return;
                }
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                ReleaseOwnership(entry);
            }
        }

        private void ReleaseOwnership(ClientEntry entry)
        {
            lock (_lifecycleGate)
            {
                _ownedClients.Remove(entry);
            }
        }

        private CancellationTokenSource? CreateConnectTimeout(CancellationToken cancellationToken)
        {
            if (!_options.ConnectTimeout.HasValue)
            {
                return null;
            }

            var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                timeout.CancelAfter(_options.ConnectTimeout.Value);
                return timeout;
            }
            catch
            {
                timeout.Dispose();
                throw;
            }
        }

        private sealed class ClientEntry
        {
            private readonly Lazy<Task<RpcClientRuntime>> _runtime;

            public ClientEntry(Func<ClientEntry, Task<RpcClientRuntime>> connect)
            {
                _runtime = new Lazy<Task<RpcClientRuntime>>(
                    () =>
                    {
                        var attempt = connect(this);
                        // A caller can stop waiting before the shared attempt fails.
                        // Observe the fault without changing its delivery to surviving waiters.
                        _ = attempt.ContinueWith(static task => { _ = task.Exception; },
                            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
                            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        return attempt;
                    },
                    LazyThreadSafetyMode.ExecutionAndPublication);
            }

            public Task<RpcClientRuntime> RuntimeTask => _runtime.Value;
        }

        private readonly struct ClientKey : IEquatable<ClientKey>
        {
            private ClientKey(
                NodeId? node,
                string endpointAddress,
                Guid clusterIncarnation,
                Guid nodeIncarnation,
                bool isExact)
            {
                Node = node;
                EndpointAddress = endpointAddress;
                ClusterIncarnation = clusterIncarnation;
                NodeIncarnation = nodeIncarnation;
                IsExact = isExact;
            }

            public NodeId? Node { get; }

            public string EndpointAddress { get; }

            public Guid ClusterIncarnation { get; }

            public Guid NodeIncarnation { get; }

            public bool IsExact { get; }

            public static ClientKey From(RouteLocation location)
            {
                var reference = location.NodeReference;
                return new ClientKey(
                    reference.Node,
                    location.Endpoint.Address,
                    reference.Cluster.Value,
                    reference.Incarnation.Value,
                    isExact: true);
            }

            public static ClientKey From(NodeEndpoint contact) => new(
                node: null,
                contact.Address,
                Guid.Empty,
                Guid.Empty,
                isExact: false);

            public bool Equals(ClientKey other) =>
                Node == other.Node
                && ClusterIncarnation == other.ClusterIncarnation
                && NodeIncarnation == other.NodeIncarnation
                && IsExact == other.IsExact
                && string.Equals(EndpointAddress, other.EndpointAddress, StringComparison.Ordinal);

            public override bool Equals(object? obj) => obj is ClientKey other && Equals(other);

            public override int GetHashCode() => HashCode.Combine(
                Node,
                EndpointAddress,
                ClusterIncarnation,
                NodeIncarnation,
                IsExact);
        }
    }
}
