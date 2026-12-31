using System;
using Lakona.Game.Abstractions;
using Lakona.Game.Abstractions.Sessions;

namespace Lakona.Game.Client;

public sealed class GameSessionRecoveryRejectedException : InvalidOperationException
{
    public GameSessionRecoveryRejectedException(GameSessionRecoveryStatus status, string? reason)
        : base(reason ?? $"Game session recovery failed: {status}.")
    {
        Status = status;
        Reason = reason;
    }

    public GameSessionRecoveryStatus Status { get; }

    internal string? Reason { get; }
    internal SessionTerminationReason TerminationReason { get; private set; } = SessionTerminationReason.Application;

    internal static GameSessionRecoveryRejectedException? FromHeartbeat(GameHeartbeatReply reply)
    {
        if (reply.Status == GameHeartbeatStatus.Ok)
            return null;
        var status = reply.Status switch
        {
            GameHeartbeatStatus.StateLost => GameSessionRecoveryStatus.StateLost,
            GameHeartbeatStatus.Terminated => GameSessionRecoveryStatus.Terminated,
            GameHeartbeatStatus.StateRefreshRequired => GameSessionRecoveryStatus.StateRefreshRequired,
            _ => throw new InvalidOperationException("Unrecognized game heartbeat status.")
        };
        return new GameSessionRecoveryRejectedException(status, reply.Message)
        {
            TerminationReason = SessionTerminationReason.Policy
        };
    }
}
