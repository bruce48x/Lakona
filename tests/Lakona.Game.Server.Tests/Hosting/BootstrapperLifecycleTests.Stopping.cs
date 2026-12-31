using System.Net;
using Lakona.Game.Server.Health;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.Hotfix;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lakona.Game.Server.Tests.Hosting;

public sealed partial class BootstrapperLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_rejects_new_work_before_application_callbacks_return(bool externalSignal)
    {
        var token = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        void Block()
        {
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(30), token)) throw new TimeoutException("Stop callback was not released.");
        }

        await using var fixture = new Fixture();
        var port = FreePort();
        var host = await fixture.BuildAsync(port, services =>
        {
            if (!externalSignal)
                services.AddSingleton<IHostedService>(new HostedLifecycleProbe(stopping: _ =>
                {
                    Block();
                    return Task.CompletedTask;
                }));
        });
        var gate = host.Services.GetRequiredService<DistributedWorkAdmissionGate>();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        await host.StartAsync(token);
        using var registration = externalSignal ? lifetime.ApplicationStopping.Register(Block) : default;
        var stopping = Task.Run(async () =>
        {
            if (externalSignal) lifetime.StopApplication();
            else await host.StopAsync(token);
        }, token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            Assert.False(stopping.IsCompleted);
            Assert.False(gate.IsOpen);
            var admitted = gate.TryEnter(out var lease);
            if (admitted) gate.Exit(lease);
            Assert.False(admitted);
            Assert.False(gate.TryOpen());
            Assert.False(host.Services.GetRequiredService<LakonaGameReadinessEvaluator>().Evaluate().Succeeded);
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            using var response = await http.GetAsync($"http://127.0.0.1:{port}/_lakona/health/ready", token);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
        finally
        {
            release.Set();
            try { await stopping; }
            finally { await StopAndDisposeAsync(host); }
        }
    }

    [Fact]
    public async Task Direct_stop_fences_before_waiting_for_hotfix_publication_and_preserves_accepted_work()
    {
        var token = TestContext.Current.CancellationToken;
        await using var fixture = new Fixture();
        var publication = new PausedPublication();
        var host = await fixture.BuildAsync(FreePort(), services =>
            services.AddSingleton<IHotfixRuntimePublicationParticipant>(publication));
        var gate = host.Services.GetRequiredService<DistributedWorkAdmissionGate>();
        var manager = host.Services.GetRequiredService<IHotfixManager>();
        await host.StartAsync(token);
        Assert.True(gate.TryEnter(out var accepted));
        publication.Pause = true;
        var reload = manager.ReloadAsync(token).AsTask();
        Task? stopping = null;
        try
        {
            await publication.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            stopping = host.StopAsync(token);
            Assert.False(stopping.IsCompleted);
            Assert.False(gate.IsOpen);
            Assert.False(gate.TryOpen());
            Assert.False(gate.TryEnter(out _));
            Assert.False(host.Services.GetRequiredService<LakonaGameReadinessEvaluator>().Evaluate().Succeeded);
            publication.Release.TrySetResult();
            Assert.True((await reload).Succeeded);
            Assert.False(stopping.IsCompleted);
        }
        finally
        {
            publication.Release.TrySetResult();
            gate.Exit(accepted);
            try
            {
                await reload;
                if (stopping is not null) await stopping;
            }
            finally { await StopAndDisposeAsync(host); }
        }
    }

    private sealed class PausedPublication : IHotfixRuntimePublicationParticipant, IHotfixRuntimePublicationTransaction
    {
        public bool Pause { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<IHotfixRuntimePublicationTransaction> PrepareAsync(
            HotfixRuntimeSnapshot previous, HotfixRuntimeSnapshot candidate, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IHotfixRuntimePublicationTransaction>(
                Pause ? this : NoopHotfixRuntimePublicationTransaction.Instance);

        public async ValueTask ActivateAsync(CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }

        public ValueTask CommitAsync(CancellationToken cancellationToken) => default;
        public ValueTask RollbackAsync(CancellationToken cancellationToken) => default;
        public ValueTask DisposeAsync() => default;
    }
}
