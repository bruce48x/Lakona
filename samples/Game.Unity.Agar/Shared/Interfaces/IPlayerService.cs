#nullable enable

using System.Collections.Generic;
using System.Threading.Tasks;
using MemoryPack;
using Lakona.Rpc.Core;
using UnityEngine;

namespace Shared.Interfaces
{
    [RpcService(1)]
    public interface ILoginService
    {
        [RpcMethod(1)]
        ValueTask<LoginReply> LoginAsync(LoginRequest req);
    }
    
    [RpcService(2, NotificationContract = typeof(IPlayerCallback))]
    public interface IPlayerService
    {
        [RpcMethod(1)]
        ValueTask StartMatchmakingAsync(MatchmakingRequest req);

        [RpcMethod(2)]
        ValueTask CancelMatchmakingAsync(CancelMatchmakingRequest req);

        [RpcMethod(4)]
        ValueTask<LeaderboardReply> GetLeaderboardAsync(LeaderboardRequest req);

        [RpcMethod(5)]
        ValueTask LogoutAsync(LogoutRequest req);
    }

    [RpcNotificationContract]
    public interface IPlayerCallback
    {
        [RpcNotification(1)]
        void OnMatchmakingStatus(MatchmakingStatusUpdate matchmakingStatus);

        [RpcNotification(2)]
        void OnMatchProgress(MatchProgressUpdate update);
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class MatchProgressUpdate
    {
        [MemoryPackOrder(0)]
        public string MatchId { get; set; } = "";
        [MemoryPackOrder(1)]
        public string RoomId { get; set; } = "";
        [MemoryPackOrder(2)]
        public int ServerTick { get; set; }
        [MemoryPackOrder(3)]
        public int RoundRemainingSeconds { get; set; }
        [MemoryPackOrder(4)]
        public long ProgressRevision { get; set; }
        [MemoryPackOrder(5)]
        public System.DateTime PublishedAtUtc { get; set; }
    }

    [RpcService(3, NotificationContract = typeof(IBattleCallback))]
    public interface IBattleService
    {
        [RpcMethod(1)]
        ValueTask<RealtimeAttachReply> AttachRealtimeAsync(RealtimeAttachRequest req);

        [RpcMethod(2)]
        ValueTask SubmitInputAsync(InputMessage req);

        [RpcMethod(3)]
        ValueTask SubmitMatchResultAsync(FrameSyncMatchResult req);

        [RpcMethod(4)]
        ValueTask<MatchReportReply> ReportMatchResultAsync(FrameSyncMatchResult req);
    }

    [RpcNotificationContract]
    public interface IBattleCallback
    {
        [RpcNotification(1)]
        void OnFrameSyncStarted(FrameSyncStart start);

        [RpcNotification(2)]
        void OnFrame(FrameSyncFrame frame);

        [RpcNotification(3)]
        void OnFrames(FrameSyncPush push);
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class LoginRequest
    {
        [MemoryPackOrder(0)]
        public string Account { get; set; } = "";
        [MemoryPackOrder(1)]
        public string Password { get; set; } = "";
        [MemoryPackOrder(2)]
        public bool GuestLogin { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class LoginReply
    {
        [MemoryPackOrder(0)]
        public int Code { get; set; }
        [MemoryPackOrder(1)]
        public string Token { get; set; } = "";
        [MemoryPackOrder(2)]
        public string PlayerId { get; set; } = "";
        [MemoryPackOrder(3)]
        public int WinCount { get; set; }
        [MemoryPackOrder(4)]
        public string Account { get; set; } = "";
        [MemoryPackOrder(5)]
        public string Password { get; set; } = "";
        [MemoryPackOrder(6)]
        public string Message { get; set; } = "";
        [MemoryPackOrder(7)]
        public int VictoryPoints { get; set; }
    }

    public static class AgarResultCodes
    {
        public const int ServerInternalError = 1000;
    }

    public static class LoginResultCodes
    {
        public const int Ok = 0;
        public const int InvalidRequest = 1;
        public const int Rejected = 2;
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class InputMessage
    {
        [MemoryPackOrder(0)]
        public string PlayerId { get; set; } = "";
        [MemoryPackOrder(1)]
        public float MoveX { get; set; }
        [MemoryPackOrder(2)]
        public float MoveY { get; set; }
        [MemoryPackOrder(3)]
        public int ServerTick { get; set; }
        [MemoryPackOrder(4)]
        public bool AddCheatMass { get; set; }
        [MemoryPackOrder(5)]
        public int LastReceivedServerTick { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class FrameSyncStart
    {
        [MemoryPackOrder(0)]
        public int ProtocolVersion { get; set; }
        [MemoryPackOrder(1)]
        public string RoomId { get; set; } = "";
        [MemoryPackOrder(2)]
        public string MatchId { get; set; } = "";
        [MemoryPackOrder(3)]
        public int RandomSeed { get; set; }
        [MemoryPackOrder(4)]
        public float FixedDeltaSeconds { get; set; }
        [MemoryPackOrder(5)]
        public int MaxPlayers { get; set; }
        [MemoryPackOrder(6)]
        public List<FrameSyncPlayer> Players { get; set; } = new();
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class FrameSyncPlayer
    {
        [MemoryPackOrder(0)]
        public string PlayerId { get; set; } = "";
        [MemoryPackOrder(1)]
        public int SeatIndex { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class FrameSyncFrame
    {
        [MemoryPackOrder(0)]
        public string MatchId { get; set; } = "";
        [MemoryPackOrder(1)]
        public int Frame { get; set; }
        [MemoryPackOrder(2)]
        public List<InputMessage> Inputs { get; set; } = new();
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class FrameSyncPush
    {
        [MemoryPackOrder(0)]
        public List<FrameSyncFrame> Frames { get; set; } = new();
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class MatchReportReply
    {
        [MemoryPackOrder(0)]
        public string RoomId { get; set; } = "";
        [MemoryPackOrder(1)]
        public string MatchId { get; set; } = "";
        [MemoryPackOrder(2)]
        public MatchReportStatus Status { get; set; }
    }

    public enum MatchReportStatus
    {
        Unknown = 0,
        Committed = 1,
        Rejected = 2
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class FrameSyncMatchResult
    {
        [MemoryPackOrder(0)]
        public string RoomId { get; set; } = "";
        [MemoryPackOrder(1)]
        public string MatchId { get; set; } = "";
        [MemoryPackOrder(2)]
        public int Frame { get; set; }
        [MemoryPackOrder(3)]
        public string WinnerPlayerId { get; set; } = "";
        [MemoryPackOrder(4)]
        public List<FrameSyncPlayerResult> Players { get; set; } = new();
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class FrameSyncPlayerResult
    {
        [MemoryPackOrder(0)]
        public string PlayerId { get; set; } = "";
        [MemoryPackOrder(1)]
        public int Rank { get; set; }
        [MemoryPackOrder(2)]
        public int Mass { get; set; }
        [MemoryPackOrder(3)]
        public bool IsWinner { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class LogoutRequest
    {
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class MatchmakingRequest
    {
        [MemoryPackOrder(0)]
        public string PlayerId { get; set; } = "";
        [MemoryPackOrder(1)]
        public string Token { get; set; } = "";
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class CancelMatchmakingRequest
    {
        [MemoryPackOrder(0)]
        public string PlayerId { get; set; } = "";
        [MemoryPackOrder(1)]
        public string Token { get; set; } = "";
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class RealtimeAttachRequest
    {
        [MemoryPackOrder(0)]
        public string PlayerId { get; set; } = "";
        [MemoryPackOrder(1)]
        public string Token { get; set; } = "";
        [MemoryPackOrder(2)]
        public string RoomId { get; set; } = "";
        [MemoryPackOrder(3)]
        public string MatchId { get; set; } = "";
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class RealtimeAttachReply
    {
        [MemoryPackOrder(0)]
        public int Code { get; set; }
        [MemoryPackOrder(1)]
        public string Message { get; set; } = "";
        [MemoryPackOrder(2)]
        public string PlayerId { get; set; } = "";
        [MemoryPackOrder(3)]
        public string RoomId { get; set; } = "";
        [MemoryPackOrder(4)]
        public string MatchId { get; set; } = "";
        [MemoryPackOrder(5)]
        public FrameSyncStart? FrameSyncStart { get; set; }
        [MemoryPackOrder(6)]
        public List<FrameSyncFrame> ReplayFrames { get; set; } = new();
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class MatchmakingStatusUpdate
    {
        [MemoryPackOrder(0)]
        public MatchmakingState State { get; set; }
        [MemoryPackOrder(1)]
        public string Message { get; set; } = "";
        [MemoryPackOrder(2)]
        public string RoomId { get; set; } = "";
        [MemoryPackOrder(3)]
        public int QueuePosition { get; set; }
        [MemoryPackOrder(4)]
        public int QueueSize { get; set; }
        [MemoryPackOrder(5)]
        public int RoomCapacity { get; set; }
        [MemoryPackOrder(6)]
        public int MatchedPlayerCount { get; set; }
        [MemoryPackOrder(7)]
        public RealtimeConnectionInfo? RealtimeConnection { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class RealtimeConnectionInfo
    {
        [MemoryPackOrder(0)]
        public RealtimeTransportKind Transport { get; set; }
        [MemoryPackOrder(1)]
        public string Host { get; set; } = "";
        [MemoryPackOrder(2)]
        public int Port { get; set; }
        [MemoryPackOrder(3)]
        public string Path { get; set; } = "";
        [MemoryPackOrder(4)]
        public string RoomId { get; set; } = "";
        [MemoryPackOrder(5)]
        public string MatchId { get; set; } = "";
        [MemoryPackOrder(6)]
        public string SessionToken { get; set; } = "";
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class WorldState
    {
        [MemoryPackOrder(0)]
        public int Tick { get; set; }
        [MemoryPackOrder(1)]
        public int RespawnDelaySeconds { get; set; }
        [MemoryPackOrder(2)]
        public List<PlayerState> Players { get; set; } = new();
        [MemoryPackOrder(3)]
        public List<PickupState> Pickups { get; set; } = new();
        [MemoryPackOrder(4)]
        public float ArenaHalfExtentX { get; set; }
        [MemoryPackOrder(5)]
        public float ArenaHalfExtentY { get; set; }
        // Seconds remaining in the current round; 0 when no active round.
        [MemoryPackOrder(6)]
        public int RoundRemainingSeconds { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class PlayerState
    {
        [MemoryPackOrder(0)]
        public string PlayerId { get; set; } = "";
        [MemoryPackOrder(1)]
        public float X { get; set; }
        [MemoryPackOrder(2)]
        public float Y { get; set; }
        [MemoryPackOrder(3)]
        public float Vx { get; set; }
        [MemoryPackOrder(4)]
        public float Vy { get; set; }
        [MemoryPackOrder(5)]
        public PlayerLifeState State { get; set; }
        [MemoryPackOrder(6)]
        public bool Alive { get; set; }
        [MemoryPackOrder(7)]
        public int RespawnRemainingSeconds { get; set; }
        [MemoryPackOrder(8)]
        public float Mass { get; set; }
        [MemoryPackOrder(9)]
        public float Radius { get; set; }
        [MemoryPackOrder(10)]
        public float MoveSpeed { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class LeaderboardRequest
    {
        [MemoryPackOrder(0)]
        public int TopN { get; set; } = 10;
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class LeaderboardReply
    {
        [MemoryPackOrder(0)]
        public int Code { get; set; }
        [MemoryPackOrder(1)]
        public string Message { get; set; } = "";
        [MemoryPackOrder(2)]
        public string PeriodStartUtc { get; set; } = "";
        [MemoryPackOrder(3)]
        public int SecondsUntilReset { get; set; }
        [MemoryPackOrder(4)]
        public List<LeaderboardEntry> Entries { get; set; } = new();
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class LeaderboardEntry
    {
        [MemoryPackOrder(0)]
        public string PlayerId { get; set; } = "";
        [MemoryPackOrder(1)]
        public int VictoryPoints { get; set; }
        [MemoryPackOrder(2)]
        public int WinCount { get; set; }
        [MemoryPackOrder(3)]
        public int Rank { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class PickupState
    {
        [MemoryPackOrder(0)]
        public PickupType Type { get; set; }
        [MemoryPackOrder(1)]
        public float X { get; set; }
        [MemoryPackOrder(2)]
        public float Y { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class PlayerDead
    {
        [MemoryPackOrder(0)]
        public string PlayerId { get; set; } = "";
        [MemoryPackOrder(1)]
        public int Tick { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class MatchEnd
    {
        [MemoryPackOrder(0)]
        public string WinnerPlayerId { get; set; } = "";
        [MemoryPackOrder(1)]
        public int Tick { get; set; }
    }

    public enum PlayerLifeState
    {
        Idle = 0,
        Move = 1,
        Dead = 2
    }

    public enum PickupType
    {
        MassPoint = 0
    }

    public enum MatchmakingState
    {
        Unknown = 0,
        Queued = 1,
        Searching = 2,
        Matched = 3,
        Canceled = 4,
        Failed = 5
    }

    public enum RealtimeTransportKind
    {
        Unknown = 0,
        WebSocket = 1,
        Kcp = 2
    }
}
