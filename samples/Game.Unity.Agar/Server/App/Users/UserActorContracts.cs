using MemoryPack;

namespace Server.App.Users;

[MemoryPackable(GenerateType.VersionTolerant)]
public sealed partial class UserLoginAndAttachRequest
{
    [MemoryPackOrder(0)]
    public string Password { get; set; } = "";

    [MemoryPackOrder(1)]
    public string ConnectionId { get; set; } = "";

    [MemoryPackOrder(2)]
    public string ControlSessionId { get; set; } = "";

}

[MemoryPackable(GenerateType.VersionTolerant)]
public sealed partial class ControlSessionRequest
{
    [MemoryPackOrder(0)]
    public string SessionId { get; set; } = "";

    [MemoryPackOrder(1)]
    public string? ConnectionId { get; set; }
}

[MemoryPackable(GenerateType.VersionTolerant)]
public sealed partial class PlayerSessionSnapshotRequest
{
}
