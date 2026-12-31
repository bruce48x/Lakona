using Lakona.Game.Server.Hotfix.Abstractions;

namespace Lakona.Game.Server.Hotfix;

// The built-in publisher serializes pointer changes with every source read,
// including direct reloads and validation outside the admin controller.
internal interface IHotfixVersionPublisher
{
    ValueTask<HotfixReloadResult> ReloadVersionAsync(HotfixVersionTransition transition, CancellationToken token);
}

internal sealed record HotfixVersionTransition(
    string Version,
    Func<CancellationToken, Task> SwitchAsync,
    Func<Exception, Task> RestoreAsync)
{
    internal async ValueTask<HotfixReloadResult> ExecuteAsync(
        Func<CancellationToken, ValueTask<HotfixReloadResult>> reload,
        Func<bool> published,
        CancellationToken token)
    {
        // Switching compensates a partial write itself. A completed switch can
        // only be undone before the runtime's publication point.
        await SwitchAsync(token).ConfigureAwait(false);
        HotfixReloadResult result;
        try
        {
            result = await reload(token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (!published()) await RestoreAsync(error).ConfigureAwait(false);
            throw;
        }

        if (!result.Succeeded && !published())
            await RestoreAsync(new InvalidOperationException(result.ErrorMessage ?? "Hotfix reload failed.")).ConfigureAwait(false);
        return result;
    }
}
