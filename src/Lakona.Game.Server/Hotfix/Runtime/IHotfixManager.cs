using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Loading;

namespace Lakona.Game.Server.Hotfix;

public interface IHotfixManager
{
    event EventHandler<HotfixReloadResult>? Reloaded;

    HotfixSnapshot Current { get; }

    /// <summary>True only if reload consumes current.txt from the supplied store.</summary>
    bool SupportsVersionActivation(string hotfixRoot) => false;

    ValueTask<HotfixReloadResult> ValidateAsync(CancellationToken cancellationToken = default);

    ValueTask<HotfixReloadResult> ValidateAsync(
        IHotfixAssemblySource source,
        CancellationToken cancellationToken = default);

    ValueTask<HotfixReloadResult> ReloadAsync(CancellationToken cancellationToken = default);
}
