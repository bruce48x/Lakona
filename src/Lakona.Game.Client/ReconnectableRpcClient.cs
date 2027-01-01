using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Lakona.Rpc.Core;

namespace Lakona.Game.Client;

/// <summary>Stable dispatch target used by generated service proxies across connection generations.</summary>
public sealed class ReconnectableRpcClient : IRpcClient
{
    private readonly object gate = new();
    private IRpcClient? current;
    private IRpcClient? candidate;
    private readonly Dictionary<(int, int), Action<IRpcClient>> registrations = [];

    // Install callbacks before hello/replay without making business calls
    // eligible. A failed candidate is always discarded by the lifecycle.
    internal void Prepare(IRpcClient client)
    {
        lock (gate)
        {
            if (current is not null || candidate is not null)
                throw new InvalidOperationException("An RPC client is already active or being prepared.");
            foreach (var registration in registrations.Values) registration(client);
            candidate = client;
        }
    }

    public void SetCurrent(IRpcClient client)
    {
        if (client == null) throw new ArgumentNullException(nameof(client));
        lock (gate)
        {
            if (ReferenceEquals(current, client)) return;
            if (!ReferenceEquals(candidate, client))
                foreach (var registration in registrations.Values) registration(client);
            current = client;
            candidate = null;
        }
    }

    public void ClearCurrent(IRpcClient client)
    {
        lock (gate)
        {
            if (ReferenceEquals(current, client)) current = null;
            if (ReferenceEquals(candidate, client)) candidate = null;
        }
    }

    public ValueTask<TResult> CallAsync<TArg, TResult>(
        RpcMethod<TArg, TResult> method,
        TArg? arg,
        CancellationToken ct = default)
    {
        IRpcClient target;
        lock (gate)
            target = current ?? throw new InvalidOperationException("Lakona game client is reconnecting.");
        return target.CallAsync(method, arg, ct);
    }

    public void RegisterNotificationHandler<TArg>(
        RpcNotificationMethod<TArg> method,
        Func<TArg, ValueTask> handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        var route = (method.ServiceId, method.MethodId);
        lock (gate)
        {
            if (registrations.ContainsKey(route))
                throw new InvalidOperationException($"Notification handler already registered for {method.ServiceId}:{method.MethodId}.");
            // A duplicate rejected by a generated binder must not become a
            // permanent registration on subsequent connection generations.
            (candidate ?? current)?.RegisterNotificationHandler(method, handler);
            registrations.Add(route, client => client.RegisterNotificationHandler(method, handler));
        }
    }
}
