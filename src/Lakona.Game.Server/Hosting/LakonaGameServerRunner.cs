using System.Reflection;
using Lakona.Game.Server.Health;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.BuildTag;
using Lakona.Game.Server.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Hosting;

internal static class LakonaGameServerRunner
{
    internal static Task RunAsync(IHost host)
    {
        return RunHostAsync(host);
    }

    private static async Task RunHostAsync(IHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Exception? primaryFailure = null;
        LakonaServerReadinessState? readiness = null;
        try
        {
            readiness = host.Services.GetService<LakonaServerReadinessState>();
            try
            {
                await host.StartAsync().ConfigureAwait(false);
            }
            catch (Exception startupFailure)
            {
                // A later hosted service (including Kestrel) can fail after the
                // node has started. Stop before disposal so module-owned resources
                // and Membership receive their normal reverse-order cleanup.
                try
                {
                    await host.StopAsync().ConfigureAwait(false);
                }
                catch (Exception cleanupFailure)
                {
                    if (!ReferenceEquals(startupFailure, cleanupFailure))
                        startupFailure.Data["Lakona.StartupCleanupFailure"] = cleanupFailure;
                    DiagnosticSink.Write(() => host.Services.GetService<ILoggerFactory>()?
                        .CreateLogger("Server.Startup")
                        .LogError(cleanupFailure, "Cleanup after server startup failure failed."));
                }

                throw;
            }

            await host.WaitForShutdownAsync().ConfigureAwait(false);
            readiness?.ListenerFailure?.Throw();
        }
        catch (Exception exception)
        {
            // A listener may have requested shutdown while StartAsync or StopAsync
            // was in progress. Report that first failure even if cleanup also failed.
            var listenerFailure = readiness?.ListenerFailure;
            if (listenerFailure is not null && !ReferenceEquals(listenerFailure.SourceException, exception))
            {
                primaryFailure = listenerFailure.SourceException;
                primaryFailure.Data["Lakona.HostLifecycleFailure"] = exception;
                listenerFailure.Throw();
            }

            primaryFailure = exception;
            throw;
        }
        finally
        {
            try
            {
                if (host is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    host.Dispose();
                }
            }
            catch (Exception disposalFailure) when (primaryFailure is not null)
            {
                // The provider (including logging) may already be disposed. Retain
                // the secondary failure without replacing the original exception.
                // Stop and Dispose can join the same failed operation. Never
                // attach an exception to its own Data as a secondary failure.
                if (!ReferenceEquals(primaryFailure, disposalFailure))
                    primaryFailure.Data["Lakona.HostDisposalFailure"] = disposalFailure;
            }
        }
    }

    internal static async Task LoadInitialHotfixAsync(
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        using var scope = services.CreateScope();
        var hotfix = scope.ServiceProvider.GetRequiredService<IHotfixManager>();
        var result = await hotfix.ReloadAsync(cancellationToken).ConfigureAwait(false);
        ILogger? GetLogger() => scope.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("Server.Hotfix");

        if (result.Succeeded)
        {
            DiagnosticSink.Write(() => GetLogger()?.LogInformation(
                "Initial hotfix load succeeded from {HotfixPath} with {MethodCount} method(s). LakonaBuildTag={LakonaBuildTag}. Version={Version}.",
                result.Current.SourcePath,
                result.Current.Methods.Count,
                HotfixBuildTag.Get(Assembly.GetEntryAssembly() ?? typeof(LakonaGameServerRunner).Assembly),
                result.Current.Version));
            return;
        }

        var diagnostics = result.Diagnostics.Count == 0
            ? ""
            : " Diagnostics: " + string.Join("; ", result.Diagnostics);
        var message =
            $"Initial hotfix load failed for '{result.RequestedPath}': {result.ErrorMessage}{diagnostics}";
        DiagnosticSink.Write(() => GetLogger()?.LogError("{Message}", message));
        throw new InvalidOperationException(message);
    }

}
