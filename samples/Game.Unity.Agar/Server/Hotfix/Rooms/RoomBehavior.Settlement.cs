using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix;
using Server.App.Leaderboard;
using Server.App.Matchmaking;
using Server.App.Rooms;
using Server.App.Routing;
using Server.App.Sessions;
using Server.App.Users;
using Server.Hotfix.Leaderboard;
using Server.Hotfix.Matchmaking;
using Server.Hotfix.Users;
using Shared.Gameplay;
using Shared.Interfaces;

namespace Server.Hotfix.Rooms;

public sealed partial class RoomBehavior
{
    public async ValueTask<RoomSettlementResult> SubmitMatchResultAsync(RoomActor self, RoomMatchResultSubmitRequest request)
    {
        var submitted = NormalizeUtc(request.SubmittedAtUtc);
        if (!self.RecordExists || self.State.Status != RoomStatus.InProgress)
            return BuildFailure(self, "Room is not running.", submitted);

        var player = FindPlayer(self, request.UserId);
        var result = request.Result;
        if (player is null || string.IsNullOrWhiteSpace(player.RealtimeSessionId) ||
            player.RealtimeSessionId != request.RealtimeSessionId ||
            result is null || result.RoomId != self.State.RoomId || result.MatchId != self.State.MatchId ||
            result.Frame < FrameSyncProtocol.RoundFrameCount || result.Frame > self.State.LastPublishedFrame)
            return BuildFailure(self, "Invalid session, match or frame.", submitted);

        var completion = BuildCompletion(self, result, submitted);
        if (completion is null)
            return BuildFailure(self, "Invalid match standings.", submitted);

        var receipt = await _actors
            .Startup<MatchmakingActor>(new MatchmakingQueueId(AgarHotfixIds.MatchmakingQueueId))
            .CallAsync(static behavior => behavior.CommitMatchAsync, completion)
            .ConfigureAwait(false);
        if (!receipt.Succeeded)
            return receipt;

        await _actors.Startup<LeaderboardActor>(new LeaderboardId(AgarHotfixIds.GlobalLeaderboardActorId))
            .CallAsync(static behavior => behavior.PublishMatchAsync, completion)
            .ConfigureAwait(false);
        foreach (var entry in completion.Results)
        {
            await _actors.Route<UserActor>(new UserId(entry.UserId))
                .CallAsync(static behavior => behavior.ClearRoomAsync, new PlayerRoomClearRequest
                {
                    UserId = entry.UserId,
                    RoomId = self.State.RoomId,
                    ClearedAtUtc = receipt.UpdatedAtUtc,
                    Reason = "Match completed."
                }).ConfigureAwait(false);
        }

        FinishRoom(self, completion, receipt);
        self.Context.RequestDeactivation();
        return receipt;
    }

    private static RoomMatchCompletion? BuildCompletion(RoomActor self, FrameSyncMatchResult result, DateTime submitted)
    {
        // Only the server's starting roster can receive awards. AI may still win the simulation.
        if (self.State.FrameSyncStart is not { } start)
            return null;
        var remaining = start.Players.Select(p => p.PlayerId).ToHashSet(StringComparer.Ordinal);
        if (remaining.Count == 0 || result.Players is null)
            return null;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var ranks = new HashSet<int>();
        var completion = new RoomMatchCompletion
        {
            RoomId = self.State.RoomId,
            MatchId = self.State.MatchId,
            FinishedAtUtc = submitted,
            Reason = "Client frame-sync simulation completed."
        };
        foreach (var entry in result.Players)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.PlayerId) || !ids.Add(entry.PlayerId) ||
                entry.Rank < 1 || !ranks.Add(entry.Rank) || entry.IsWinner != (entry.Rank == 1))
                return null;
            if (entry.IsWinner)
                completion.WinnerUserId = entry.PlayerId;
            if (remaining.Remove(entry.PlayerId))
                completion.Results.Add(new RoomSettlementEntry
                {
                    UserId = entry.PlayerId,
                    Rank = entry.Rank,
                    Mass = entry.Mass,
                    IsWinner = entry.IsWinner
                });
            else if (!VictoryPointAwards.IsBotPlayer(entry.PlayerId))
                return null;
        }
        if (remaining.Count != 0 || (!string.IsNullOrEmpty(result.WinnerPlayerId) &&
            result.WinnerPlayerId != completion.WinnerUserId))
            return null;

        return completion;
    }

    private static void FinishRoom(RoomActor self, RoomMatchCompletion match, RoomSettlementResult receipt)
    {
        self.State.Status = RoomStatus.Finished;
        self.State.FinishedAtUtc = receipt.UpdatedAtUtc;
        self.State.WinnerUserId = receipt.WinnerUserId;
        self.State.SettlementId = receipt.SettlementId;
        self.State.Message = match.Reason;
        self.State.LastUpdatedAtUtc = receipt.UpdatedAtUtc;
        foreach (var result in match.Results)
        {
            if (FindPlayer(self, result.UserId) is not { } player)
                continue;
            player.Rank = result.Rank;
            player.IsReady = false;
            player.IsConnected = false;
            player.LastSeenAtUtc = receipt.UpdatedAtUtc;
        }

        self.State.Revision += 1;
        DestroyFrameRelayTimer(self);
    }
}
