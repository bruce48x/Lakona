using Microsoft.Extensions.Hosting;

namespace Lakona.Game.Server.Tests.Hosting;

internal sealed class HostedLifecycleProbe(
    Func<CancellationToken, Task>? started = null,
    Func<CancellationToken, Task>? stopping = null) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => started?.Invoke(cancellationToken) ?? Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => stopping?.Invoke(cancellationToken) ?? Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
