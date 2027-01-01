using System.Runtime.CompilerServices;
using Lakona.Rpc.Server;

namespace Lakona.Game.Server.Sessions;

// Admission and the response scope share a unique request object, including
// across actor mailboxes. Connections can carry several concurrent requests.
internal sealed class GameResponsePublications(GameSessionKey? session)
{
    private static readonly ConditionalWeakTable<RpcSessionRequestGateContext, GameResponsePublications> Origins = new();
    private readonly object _gate = new();
    private GameSessionKey? _session = session;

    internal static void Begin(RpcSessionRequestGateContext request, GameSessionKey? session) =>
        Origins.Add(request, new GameResponsePublications(session));

    // Login or recovery may establish the first binding inside the request.
    // A different connection, a rollback or a later takeover cannot retarget it.
    internal static void Bound(string connectionId, GameSessionKey session)
    {
        if (RpcResponsePublicationScope.Capture() is not { Admission: { } request } scope ||
            request.Connection.ConnectionId != connectionId || !Origins.TryGetValue(request, out var origin)) return;
        lock (origin._gate)
            if (!scope.IsClosed) origin._session ??= session;
    }

    internal static void Register(GameSessionKey target, Task<ClientNotificationStatus> completion)
    {
        if (RpcResponsePublicationScope.Capture() is not { } scope) return;
        GameResponsePublications? origin = null;
        if (scope.Admission is { } request) Origins.TryGetValue(request, out origin);
        if (origin is not null && !origin.Includes(target)) return;

        // Only the delivery outcome belongs to the response. The queue owns
        // the command and its payload for the lifetime of the actual write.
        RpcResponsePublicationScope.Register((_, ct) =>
            origin is null || origin.Includes(target)
                ? AwaitDeliveryAsync(completion, ct)
                : default);
    }

    private bool Includes(GameSessionKey target)
    {
        lock (_gate)
            return _session is null || _session == target;
    }

    private static async ValueTask AwaitDeliveryAsync(Task<ClientNotificationStatus> completion, CancellationToken ct)
    {
        var status = await completion.WaitAsync(ct).ConfigureAwait(false);
        if (status != ClientNotificationStatus.Accepted)
            throw new InvalidOperationException($"Client notification publication failed: {status}.");
    }
}
