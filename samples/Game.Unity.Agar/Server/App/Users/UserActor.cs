using Server.App.Routing;
using Server.App.Sessions;
using Server.App.Rooms;
using Lakona.Game.Server.Hotfix.Timers;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server;

namespace Server.App.Users;

[NodeRole("data")]
public sealed class UserActor : Actor<UserId>
{
    internal bool ControlAttached;
    internal bool DeactivationRequested;
    internal readonly List<RoomPlayerLeaveRequest> PendingRoomLeaves = new();
    internal TimerId RoomLeaveRetryTimer;
    internal PlayerSessionState Session = new();
}
