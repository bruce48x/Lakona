using System.Reflection;
using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Health;
using Lakona.Game.Server.Hotfix.BuildTag;
using Lakona.Game.Server.Hotfix;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Hosting;

internal sealed class LakonaServerStartupHostedService(
    LakonaGameRuntimeOptions runtimeOptions,
    LakonaServerReadinessState readiness,
    DistributedWorkAdmissionGate admissionGate,
    ILogger<LakonaServerStartupHostedService> logger,
    IHostApplicationLifetime lifetime,
    IClusterNodeDescriptorRefresher? descriptorRefresher = null,
    IHotfixManager? hotfixManager = null) : IHostedLifecycleService, IDisposable
{
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    private CancellationTokenRegistration started;

    public async Task StartedAsync(CancellationToken cancellationToken)
    {
        // All fallible preparation belongs to StartAsync's failure path. Other
        // IHostedLifecycleService.StartedAsync calls can still fail after ours.
        try
        {
            readiness.ListenerFailure?.Throw();
            if (descriptorRefresher is IStartupDescriptorPublisher publisher)
                await publisher.PublishForStartupAsync(cancellationToken).ConfigureAwait(false);
            else if (descriptorRefresher is not null)
                await descriptorRefresher.RefreshAsync(cancellationToken).ConfigureAwait(false);

            readiness.ListenerFailure?.Throw();
            cancellationToken.ThrowIfCancellationRequested();
            var buildTag = HotfixBuildTag.Get(Assembly.GetEntryAssembly() ?? typeof(LakonaServerStartupHostedService).Assembly);
            started = lifetime.ApplicationStarted.UnsafeRegister(_ => CommitStartup(buildTag), null);
        }
        catch
        {
            admissionGate.Fence(ClusterShutdownReason.StartupFailed);
            readiness.ListenerFailure?.Throw();
            throw;
        }
    }

    private void CommitStartup(string buildTag)
    {
        // The host signals ApplicationStarted only after all startup stages.
        // The readiness endpoint checks both local readiness and the open gate.
        if (lifetime.ApplicationStopping.IsCancellationRequested || !readiness.MarkReady())
        {
            admissionGate.Fence();
            return;
        }
        if (!admissionGate.TryOpen())
        {
            readiness.MarkStopping();
            return;
        }
        logger.LogInformation(
            "Lakona server started successfully. NodeId={NodeId}. LakonaBuildTag={LakonaBuildTag}.",
            runtimeOptions.Node.Id,
            buildTag);
    }

    public void Dispose() => started.Unregister();

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        // Direct host stops enter StoppingAsync before the lifetime token
        // fires. Fence before waiting for any in-flight reload transaction.
        admissionGate.Fence();
        readiness.MarkStopping();
        if (hotfixManager is HotfixManager manager)
            await manager.BeginStoppingAsync().ConfigureAwait(false);
        var drain = await admissionGate.DrainForShutdownAsync(cancellationToken).ConfigureAwait(false);
        if (drain == ClusterDrainOutcome.Canceled)
            throw new OperationCanceledException("Distributed work drain was canceled.", cancellationToken);
        if (drain != ClusterDrainOutcome.Completed)
        {
            throw new InvalidOperationException(
                "Distributed work did not drain before server listener shutdown.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
