using MemoryPack;

namespace Game.Rpc.Contracts
{
    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class RevisionRequest
    {
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class RevisionReply
    {
        [MemoryPackOrder(0)]
        public int Revision { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class ProgressRequest
    {
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class ProgressReply
    {
        [MemoryPackOrder(0)]
        public int Progress { get; set; }
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class InventoryNotify
    {
        [MemoryPackOrder(0)]
        public string Message { get; set; } = "";
    }

    [MemoryPackable(GenerateType.VersionTolerant)]
    public partial class QuestNotify
    {
        [MemoryPackOrder(0)]
        public string Message { get; set; } = "";
    }
}
