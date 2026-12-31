using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Dispatch;

namespace Lakona.Game.Server.Hotfix;

internal sealed class HotfixPublicationState
{
    public static HotfixPublicationState Empty { get; } = new(
        new HotfixSnapshot(null, null, null, 0, Array.Empty<HotfixMethodKey>(), null, null, null),
        new HotfixRuntimeSnapshot(
            new HotfixServiceInvoker(HotfixDispatch.CurrentFallback),
            EmptyServiceProvider.Instance),
        HotfixDispatch.CurrentFallback);

    public HotfixPublicationState(
        HotfixSnapshot snapshot,
        HotfixRuntimeSnapshot runtime,
        HotfixDispatchTable dispatchTable)
    {
        Snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        Runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        DispatchTable = dispatchTable ?? throw new ArgumentNullException(nameof(dispatchTable));
    }

    public HotfixSnapshot Snapshot { get; }

    public HotfixRuntimeSnapshot Runtime { get; }

    public HotfixDispatchTable DispatchTable { get; }

    internal HotfixPublicationState WithSnapshot(HotfixSnapshot snapshot) =>
        new(snapshot, Runtime, DispatchTable);

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public static EmptyServiceProvider Instance { get; } = new();

        public object? GetService(Type serviceType)
        {
            return null;
        }
    }
}
