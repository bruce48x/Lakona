using System.Net;
using Lakona.Game.Server.Health;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.Tests.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lakona.Game.Server.Tests.Hosting;

[Collection<MembershipDiagnosticsCollection>]
public sealed partial class BootstrapperLifecycleTests
{
    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public async Task Membership_expiry_stops_the_host_and_workers_even_when_diagnostics_throw(
        bool fireTimer, bool failLogger, bool failMetric)
    {
        var token = TestContext.Current.CancellationToken;
        var time = new MembershipTestTimeProvider();
        var logger = new ThrowingLogger<MembershipTableHostedService>(LogLevel.Critical);
        await using var fixture = new Fixture();
        var port = FreePort();
        var host = await fixture.BuildAsync(port, services =>
        {
            services.AddSingleton<TimeProvider>(time);
            if (failLogger) services.AddSingleton<ILogger<MembershipTableHostedService>>(logger);
        });
        var gate = host.Services.GetRequiredService<DistributedWorkAdmissionGate>();
        var service = host.Services.GetRequiredService<MembershipTableHostedService>();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/_lakona/health/")
        };
        try
        {
            await host.StartAsync(token);
            using var metric = new MembershipMetricFault("lakona.game.cluster.membership.lifecycle",
                "lakona.game.cluster.membership.state", "table_unavailable", failMetric);
            using var ready = await client.GetAsync("ready", token);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
            Assert.True(gate.TryEnter(out var work));
            try
            {
                time.Advance(TimeSpan.FromSeconds(31), fireTimer);
                using var first = await client.GetAsync("ready", token);
                using var second = await client.GetAsync("ready", token);
                using var live = await client.GetAsync("live", token);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, second.StatusCode);
                Assert.Equal(HttpStatusCode.OK, live.StatusCode);
                Assert.True(lifetime.ApplicationStopping.IsCancellationRequested);
                await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), token);
                Assert.False(gate.TryEnter(out _));
                Assert.Equal(ClusterShutdownReason.SafetyWindowExpired, service.Shutdown.Current.Reason);
                time.Advance(TimeSpan.Zero);
                Assert.Equal(failLogger ? 1 : 0, logger.Attempts);
                Assert.Equal(1, metric.Attempts);
                Assert.False(gate.DrainForShutdownAsync(token).IsCompleted);
            }
            finally { gate.Exit(work); }
            Assert.Equal(ClusterDrainOutcome.Completed, await gate.DrainForShutdownAsync(token));
        }
        finally { await StopAndDisposeAsync(host); }
    }
}
