using System.Security.Cryptography;
using System.Text;
using Server.App.Routing;
using Server.App.Sessions;
using Server.App.Users;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Abstractions;
using Server.App.Rooms;
using Server.Hotfix.Rooms;
using Lakona.Game.Server.Hotfix.Timers;
using Microsoft.Extensions.Logging;

namespace Server.Hotfix.Users;

[HotfixBehaviorOf(typeof(UserActor))]
public sealed partial class UserBehavior
{
    private readonly PostgresUserStore _userStore;
    private readonly ActorAccess _actors;

    private readonly ILogger<UserBehavior> _logger;

    public UserBehavior(PostgresUserStore userStore, ActorAccess actors, ILogger<UserBehavior> logger)
    {
        _userStore = userStore;
        _actors = actors;
        _logger = logger;
    }

    [ActorMethod("login-and-attach")]
    public async ValueTask<UserLoginResult> LoginAndAttachAsync(
        UserActor self,
        UserLoginAndAttachRequest request)
    {
        // A login already in the mailbox can run while the activation drains.
        if (self.DeactivationRequested)
            throw new InvalidOperationException("The previous session is logging out. Please retry login.");

        var result = await LoginAsync(self, request.Password).ConfigureAwait(false);
        var previous = self.Session;
        if (previous.CurrentRoomId.Length != 0 && previous.ControlSessionId != request.ControlSessionId)
        {
            if (!self.RoomLeaveRetryTimer.IsValid)
            {
                var interval = TimeSpan.FromSeconds(10);
                self.RoomLeaveRetryTimer = self.CreatePeriodicTimer(
                    static (UserBehavior behavior) => behavior.RetryRoomLeavesAsync, interval, interval);
            }
            self.PendingRoomLeaves.Add(new RoomPlayerLeaveRequest
            {
                UserId = result.UserId,
                RoomId = previous.CurrentRoomId,
                ControlSessionId = previous.ControlSessionId,
                LeftAtUtc = result.LastLoginAtUtc,
                Reason = "Control session replaced"
            });
        }
        AttachSession(self, result, request);
        result.HasPendingRoomLeaves = self.PendingRoomLeaves.Count != 0;
        return result;
    }

    [global::Lakona.Game.Server.Hotfix.Abstractions.ActorTimer]
    private ValueTask RetryRoomLeavesAsync(UserActor self, TimerTick tick) => FlushRoomLeavesAsync(self, new());

    public async ValueTask FlushRoomLeavesAsync(UserActor self, FlushRoomLeavesRequest request)
    {
        for (var index = self.PendingRoomLeaves.Count - 1; index >= 0; index--)
        {
            var leave = self.PendingRoomLeaves[index];
            try
            {
                // Leave also checks the old control session ID. A missing seat is already clean.
                await _actors.Route<RoomActor>(new RoomId(leave.RoomId))
                    .CallAsync(static behavior => behavior.LeaveAsync, leave).ConfigureAwait(false);
            }
            catch (ActorNotFoundException)
            {
                // The old room has already been released.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Will retry leaving room {RoomId} for player {UserId}.", leave.RoomId, leave.UserId);
                continue;
            }
            self.PendingRoomLeaves.RemoveAt(index);
        }

        if (self.PendingRoomLeaves.Count == 0 && self.RoomLeaveRetryTimer.IsValid)
        {
            self.DestroyTimer(self.RoomLeaveRetryTimer);
            self.RoomLeaveRetryTimer = default;
            if (!self.ControlAttached)
                RequestDeactivation(self);
        }
    }

    private async ValueTask<UserLoginResult> LoginAsync(UserActor self, string password)
    {
        var userId = self.Context.Key;
        var passwordHash = ComputePasswordHash(password);
        var prior = await _userStore.LoadAsync(userId).ConfigureAwait(false);
        if (prior is not null && !string.Equals(prior.PasswordHash, passwordHash, StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid password.");

        var now = _userStore.UtcNow;
        var candidate = new PersistedUser
        {
            UserId = userId,
            PasswordHash = passwordHash,
            LoginCount = checked((prior?.LoginCount ?? 0) + 1),
            CreatedAtUtc = prior?.CreatedAtUtc ?? now,
            LastLoginAtUtc = now
        };
        var totals = await _userStore.SaveLoginAsync(candidate).ConfigureAwait(false);
        return new UserLoginResult
        {
            UserId = userId,
            SessionToken = Guid.NewGuid().ToString("N"),
            LoginCount = candidate.LoginCount,
            LastLoginAtUtc = now,
            WinCount = Math.Max(0, totals.WinCount),
            VictoryPoints = Math.Max(0, totals.VictoryPoints)
        };
    }

    public ValueTask<PlayerSessionSnapshot> BeginControlReleaseAsync(UserActor self, ControlSessionRequest request)
    {
        var session = self.Session;
        if (!OwnsControlSession(session, request.SessionId) ||
            (request.ConnectionId is not null && session.ConnectionId != request.ConnectionId))
        {
            return ValueTask.FromResult(new PlayerSessionSnapshot());
        }

        var snapshot = BuildSnapshot(self);
        // Prevent new gameplay operations while queue and room cleanup is in flight.
        session.SessionToken = "";
        return ValueTask.FromResult(snapshot);
    }

    public ValueTask CompleteControlReleaseAsync(UserActor self, ControlSessionRequest request)
    {
        var session = self.Session;
        if (OwnsControlSession(session, request.SessionId) && session.SessionToken.Length == 0)
        {
            self.ControlAttached = false;
            if (self.PendingRoomLeaves.Count == 0)
                RequestDeactivation(self);
        }

        return default;
    }

    private static bool OwnsControlSession(PlayerSessionState session, string sessionId) =>
        !string.IsNullOrEmpty(sessionId) && session.ControlSessionId == sessionId;

    private static void RequestDeactivation(UserActor self)
    {
        self.Context.RequestDeactivation();
        self.DeactivationRequested = true;
    }

    private static void AttachSession(UserActor self, UserLoginResult login, UserLoginAndAttachRequest request)
    {
        // Publish the new binding once, after persistence and previous-room bookkeeping succeeded.
        self.Session = new PlayerSessionState
        {
            UserId = login.UserId,
            SessionToken = login.SessionToken,
            ConnectionId = request.ConnectionId,
            ControlSessionId = request.ControlSessionId
        };
        self.ControlAttached = true;
    }

    public ValueTask AttachRealtimeAsync(UserActor self, PlayerRealtimeAttachRequest request)
    {
        var userId = NormalizeUserId(request.UserId);
        EnsureState(self, userId);

        var session = self.Session;
        if (!string.Equals(session.SessionToken, request.SessionToken, StringComparison.Ordinal) ||
            !string.Equals(session.CurrentRoomId, request.RoomId, StringComparison.Ordinal) ||
            !string.Equals(session.CurrentMatchId, request.MatchId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Realtime session attach rejected.");
        }

        session.RealtimeSessionId = request.RealtimeSessionId;

        return default;
    }

    public async ValueTask ClearRealtimeAsync(UserActor self, PlayerRealtimeClearRequest request)
    {
        var userId = NormalizeUserId(request.UserId);
        EnsureState(self, userId);

        var session = self.Session;
        if (!string.Equals(session.RealtimeSessionId, request.RealtimeSessionId, StringComparison.Ordinal))
        {
            return;
        }

        session.RealtimeSessionId = "";

        var currentRoomId = self.Session.CurrentRoomId;
        if (!string.IsNullOrWhiteSpace(currentRoomId))
        {
            try
            {
                await _actors
                    .Route<RoomActor>(new RoomId(currentRoomId))
                    .CallAsync(
                        static behavior => behavior.ClearRealtimeAsync,
                        new RoomRealtimeClearRequest
                        {
                            UserId = userId,
                            RoomId = currentRoomId,
                            RealtimeSessionId = request.RealtimeSessionId,
                            ClearedAtUtc = request.ClearedAtUtc,
                            Reason = request.Reason
                        })
                    .ConfigureAwait(false);
            }
            catch (ActorNotFoundException)
            {
                // The room may already have been released; the user's realtime state is still cleared.
            }
        }
    }

    public ValueTask<PlayerSessionQueueResult> MarkQueuedAsync(UserActor self, PlayerSessionQueueRequest request)
    {
        var session = self.Session;
        if (!OwnsControlSession(session, request.ControlSessionId) || session.SessionToken.Length == 0 ||
            session.CurrentRoomId.Length != 0)
            return ValueTask.FromResult(new PlayerSessionQueueResult());

        session.MatchmakingTicketId = request.TicketId;
        return ValueTask.FromResult(new PlayerSessionQueueResult { Queued = true });
    }

    public ValueTask ClearQueueAsync(UserActor self, PlayerSessionQueueClearRequest request)
    {
        var session = self.Session;
        if (session.MatchmakingTicketId == request.TicketId)
            session.MatchmakingTicketId = "";

        return default;
    }

    public ValueTask<RoomAssignmentReply> AssignRoomAsync(UserActor self, PlayerRoomAssignment request)
    {
        var session = self.Session;
        if (!OwnsControlSession(session, request.ControlSessionId) || session.SessionToken.Length == 0 ||
            session.SessionToken != request.SessionToken || request.TicketId.Length == 0)
            return ValueTask.FromResult(new RoomAssignmentReply());

        if (session.CurrentRoomId.Length != 0)
            return ValueTask.FromResult(new RoomAssignmentReply
            {
                Accepted = session.CurrentRoomId == request.RoomId && session.CurrentMatchId == request.MatchId &&
                    session.AssignedTicketId == request.TicketId
            });
        if (session.MatchmakingTicketId != request.TicketId)
            return ValueTask.FromResult(new RoomAssignmentReply());

        session.AssignedTicketId = request.TicketId;
        session.CurrentRoomId = request.RoomId;
        session.CurrentMatchId = request.MatchId;
        session.SeatIndex = request.SeatIndex;
        session.MatchmakingTicketId = "";
        session.RuntimeGateway = CloneGateway(request.RuntimeGateway);

        return ValueTask.FromResult(new RoomAssignmentReply { Accepted = true });
    }

    public ValueTask ClearRoomAsync(UserActor self, PlayerRoomClearRequest request)
    {
        var userId = NormalizeUserId(request.UserId);
        EnsureState(self, userId);

        var session = self.Session;
        if (string.IsNullOrWhiteSpace(request.RoomId) || string.Equals(session.CurrentRoomId, request.RoomId, StringComparison.Ordinal))
        {
            session.CurrentRoomId = "";
            session.AssignedTicketId = "";
            session.CurrentMatchId = "";
            session.SeatIndex = -1;
        }

        return default;
    }

    public ValueTask MarkControlResumedAsync(UserActor self, PlayerSessionResumeRequest request)
    {
        var session = self.Session;
        if (string.Equals(self.Session.UserId, request.UserId, StringComparison.Ordinal) &&
            OwnsControlSession(session, request.SessionId) && session.SessionToken.Length != 0)
        {
            session.ConnectionId = request.ConnectionId;
        }
        return default;
    }

    public ValueTask MarkControlDisconnectedAsync(UserActor self, PlayerSessionDisconnectRequest request)
    {
        var session = self.Session;
        if (OwnsControlSession(session, request.ControlSessionId) && session.ConnectionId == request.ConnectionId)
        {
            session.ConnectionId = "";
        }

        return default;
    }

    public ValueTask<PlayerSessionSnapshot> GetSnapshotAsync(UserActor self, PlayerSessionSnapshotRequest request)
    {
        return new ValueTask<PlayerSessionSnapshot>(BuildSnapshot(self));
    }

    private static string ComputePasswordHash(string password)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        return Convert.ToHexString(bytes);
    }

    private static void EnsureState(UserActor self, string userId)
    {
        if (!string.Equals(self.Context.Key, userId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Player session actor id does not match the requested user id.");
        }
        self.Session.UserId = userId;
    }

    private static PlayerSessionSnapshot BuildSnapshot(UserActor self)
    {
        if (string.IsNullOrEmpty(self.Session.UserId))
        {
            return new PlayerSessionSnapshot
            {
                UserId = self.Context.Key
            };
        }

        var session = self.Session;
        return new PlayerSessionSnapshot
        {
            UserId = session.UserId,
            SessionToken = session.SessionToken,
            ConnectionId = session.ConnectionId,
            ControlSessionId = session.ControlSessionId,
            RealtimeSessionId = session.RealtimeSessionId,
            MatchmakingTicketId = session.MatchmakingTicketId,
            CurrentRoomId = session.CurrentRoomId,
            CurrentMatchId = session.CurrentMatchId,
            SeatIndex = session.SeatIndex,
            RuntimeGateway = CloneGateway(session.RuntimeGateway)
        };
    }

    private static string NormalizeUserId(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("User id is required.", nameof(userId));
        }

        return userId;
    }

    private static GatewayEndpointDescriptor CloneGateway(GatewayEndpointDescriptor? gateway)
    {
        if (gateway is null)
        {
            return new GatewayEndpointDescriptor();
        }

        return new GatewayEndpointDescriptor
        {
            InstanceId = gateway.InstanceId,
            Transport = gateway.Transport,
            Host = gateway.Host,
            Port = gateway.Port,
            Path = gateway.Path
        };
    }
}
