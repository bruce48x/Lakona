using Server.Hotfix.Sessions;
using Server.App.Routing;
using Server.App.Rooms;
using Server.App.Sessions;
using Server.App.Users;
using Lakona.Game.Abstractions;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Sessions;
using Server.App.Generated;
using Server.Hotfix.Users;
using Shared.Interfaces;

namespace Server.Hotfix.Rooms;

[HotfixService(typeof(IBattleService))]
internal sealed class BattleService
{
    private const string RoomIdSessionItemKey = "roomId";
    private const string MatchIdSessionItemKey = "matchId";
    private const string RealtimeSessionIdSessionItemKey = "realtimeSessionId";

    private readonly LocalActorNodeIdentity _localNode;
    private readonly ActorAccess _actors;

    public BattleService(
        ActorAccess actors,
        LocalActorNodeIdentity localNode)
    {
        _actors = actors;
        _localNode = localNode;
    }

    public async ValueTask<RealtimeAttachReply> AttachRealtimeAsync(BattleServiceCall<RealtimeAttachRequest> call)
    {
        var req = call.Request;
        if (string.IsNullOrWhiteSpace(req.PlayerId) ||
            string.IsNullOrWhiteSpace(req.Token) ||
            string.IsNullOrWhiteSpace(req.RoomId) ||
            string.IsNullOrWhiteSpace(req.MatchId))
        {
            return new RealtimeAttachReply
            {
                Code = 1,
                Message = "Realtime attach request is incomplete."
            };
        }

        var sessionSnapshot = await _actors
            .Route<UserActor>(new UserId(req.PlayerId))
            .CallAsync(
                static behavior => behavior.GetSnapshotAsync,
                new PlayerSessionSnapshotRequest())
            .ConfigureAwait(false);
        if (!string.Equals(sessionSnapshot.SessionToken, req.Token, StringComparison.Ordinal) ||
            !string.Equals(sessionSnapshot.CurrentRoomId, req.RoomId, StringComparison.Ordinal) ||
            !string.Equals(sessionSnapshot.CurrentMatchId, req.MatchId, StringComparison.Ordinal))
        {
            return new RealtimeAttachReply
            {
                Code = 2,
                Message = "Realtime session attach rejected."
            };
        }

        if (!IsLocalRuntimeOwner(sessionSnapshot.RuntimeGateway))
        {
            return new RealtimeAttachReply
            {
                Code = 3,
                Message = "Realtime session must attach to the runtime owner gateway."
            };
        }

        GameSessionKey realtimeSession;
        if (call.CurrentSession is { } currentSession)
        {
            if (!string.Equals(currentSession.OwnerKey, req.PlayerId, StringComparison.Ordinal))
            {
                return new RealtimeAttachReply
                {
                    Code = 2,
                    Message = "Realtime session attach rejected."
                };
            }

            realtimeSession = currentSession;
        }
        else
        {
            realtimeSession = await call.GameServer
                .StartSessionAsync<RealtimeSessionLifecycle>(req.PlayerId, call.ConnectionId)
                .ConfigureAwait(false);
        }
        try
        {
            await _actors
                .Route<UserActor>(new UserId(req.PlayerId))
                .CallAsync(
                    static behavior => behavior.AttachRealtimeAsync,
                    new PlayerRealtimeAttachRequest
                    {
                        UserId = req.PlayerId,
                        SessionToken = req.Token,
                        RoomId = req.RoomId,
                        MatchId = req.MatchId,
                        RealtimeSessionId = realtimeSession.SessionId
                    })
                .ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            await call.GameServer
                .TerminateSessionAsync(
                    realtimeSession,
                    SessionTerminationReason.Unauthorized,
                    "Realtime session attach rejected.")
                .ConfigureAwait(false);
            return new RealtimeAttachReply
            {
                Code = 2,
                Message = "Realtime session attach rejected."
            };
        }

        var ready = await _actors
            .Local<RoomActor>(new RoomId(req.RoomId))
            .CallAsync(
                static behavior => behavior.SetReadyAsync,
                new RoomPlayerReadyRequest
            {
                UserId = req.PlayerId,
                RoomId = req.RoomId,
                IsReady = true,
                RealtimeSessionId = realtimeSession.SessionId,
                UpdatedAtUtc = DateTime.UtcNow
            })
            .ConfigureAwait(false);
        if (!ready.Succeeded)
        {
            await _actors
                .Route<UserActor>(new UserId(req.PlayerId))
                .CallAsync(
                    static behavior => behavior.ClearRealtimeAsync,
                    new PlayerRealtimeClearRequest
                {
                    UserId = req.PlayerId,
                    RealtimeSessionId = realtimeSession.SessionId,
                    ClearedAtUtc = DateTime.UtcNow,
                    Reason = ready.Message
                })
                .ConfigureAwait(false);
            await call.GameServer
                .TerminateSessionAsync(
                    realtimeSession,
                    SessionTerminationReason.Policy,
                    ready.Message)
                .ConfigureAwait(false);
            return new RealtimeAttachReply
            {
                Code = 4,
                Message = ready.Message
            };
        }

        await call.GameServer
            .SetSessionItemAsync(realtimeSession, RoomIdSessionItemKey, GameSessionItemValue.FromString(req.RoomId))
            .ConfigureAwait(false);
        await call.GameServer
            .SetSessionItemAsync(realtimeSession, MatchIdSessionItemKey, GameSessionItemValue.FromString(req.MatchId))
            .ConfigureAwait(false);
        await call.GameServer
            .SetSessionItemAsync(realtimeSession, RealtimeSessionIdSessionItemKey, GameSessionItemValue.FromString(realtimeSession.SessionId))
            .ConfigureAwait(false);
        var frameSync = await _actors
            .Local<RoomActor>(new RoomId(req.RoomId))
            .CallAsync(
                static behavior => behavior.GetFrameSyncSnapshotAsync,
                new RoomFrameSyncSnapshotRequest())
            .ConfigureAwait(false);
        return new RealtimeAttachReply
        {
            Code = 0,
            Message = "Realtime session attached.",
            PlayerId = req.PlayerId,
            RoomId = req.RoomId,
            MatchId = req.MatchId,
            FrameSyncStart = frameSync.Start,
            ReplayFrames = frameSync.Frames
        };
    }

    public async ValueTask SubmitInputAsync(BattleServiceCall<InputMessage> call)
    {
        var req = call.Request;
        var playerId = call.CurrentSession?.OwnerKey;
        if (string.IsNullOrWhiteSpace(playerId))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(req.PlayerId) &&
            !string.Equals(req.PlayerId, playerId, StringComparison.Ordinal))
        {
            return;
        }

        var roomId = call.CurrentSessionItems.GetString(RoomIdSessionItemKey);
        var realtimeSessionId = call.CurrentSessionItems.GetString(RealtimeSessionIdSessionItemKey);
        if (string.IsNullOrWhiteSpace(roomId) ||
            string.IsNullOrWhiteSpace(realtimeSessionId))
        {
            return;
        }

        await _actors
            .Local<RoomActor>(new RoomId(roomId))
            .CallAsync(
                static behavior => behavior.SubmitInputAsync,
                new RoomInputSubmitRequest
            {
                RoomId = roomId,
                UserId = playerId,
                RealtimeSessionId = realtimeSessionId,
                Input = req,
                SubmittedAtUtc = DateTime.UtcNow
            })
            .ConfigureAwait(false);
    }

    // Method 3 remains a best-effort, void RPC for existing clients.
    public async ValueTask SubmitMatchResultAsync(BattleServiceCall<FrameSyncMatchResult> call) =>
        _ = await ReportMatchResultAsync(call).ConfigureAwait(false);

    public async ValueTask<MatchReportReply> ReportMatchResultAsync(BattleServiceCall<FrameSyncMatchResult> call)
    {
        var playerId = call.CurrentSession?.OwnerKey;
        var roomId = call.CurrentSessionItems.GetString(RoomIdSessionItemKey);
        var matchId = call.CurrentSessionItems.GetString(MatchIdSessionItemKey);
        var realtimeSessionId = call.CurrentSessionItems.GetString(RealtimeSessionIdSessionItemKey);
        var reply = new MatchReportReply
        {
            RoomId = call.Request.RoomId,
            MatchId = call.Request.MatchId,
            Status = MatchReportStatus.Rejected
        };
        if (string.IsNullOrWhiteSpace(playerId) ||
            string.IsNullOrWhiteSpace(roomId) || roomId != call.Request.RoomId ||
            string.IsNullOrWhiteSpace(matchId) || matchId != call.Request.MatchId ||
            string.IsNullOrWhiteSpace(realtimeSessionId) || realtimeSessionId != call.CurrentSession?.SessionId)
            return reply;

        try
        {
            var receipt = await _actors.Local<RoomActor>(new RoomId(roomId))
                .CallAsync(static behavior => behavior.SubmitMatchResultAsync, new RoomMatchResultSubmitRequest
                {
                    RoomId = roomId,
                    UserId = playerId,
                    RealtimeSessionId = realtimeSessionId,
                    Result = call.Request,
                    SubmittedAtUtc = DateTime.UtcNow
                }).ConfigureAwait(false);
            reply.Status = receipt.Succeeded ? MatchReportStatus.Committed : MatchReportStatus.Rejected;
        }
        catch (ActorNotFoundException)
        {
            // Another player may already have settled and closed the room.
            reply.Status = MatchReportStatus.Unknown;
        }

        return reply;
    }

    private bool IsLocalRuntimeOwner(GatewayEndpointDescriptor? gateway)
    {
        return gateway is not null &&
            !string.IsNullOrWhiteSpace(gateway.InstanceId) &&
            string.Equals(gateway.InstanceId, _localNode.NodeId.Value, StringComparison.Ordinal);
    }
}
