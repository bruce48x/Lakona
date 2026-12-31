using System.Text.Json;
using Lakona.Game.Server.Configuration;
using Lakona.Game.Server.Guardrails;
using Lakona.Game.Server.Health;
using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.HotfixAdmin;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lakona.Game.Server.Hotfix.Tests;

public sealed partial class HotfixActivationRetryTests
{
    [Fact]
    public async Task Ready_checks_only_the_published_dll_across_activation_rollback_and_old_leases()
    {
        var participant = new BlockingPublicationParticipant();
        await using var fixture = await Fixture.CreateAsync(participant);
        var admin = fixture.BuiltInAdmin;
        await fixture.WriteVersionAsync("v3");
        var settings = new LakonaGameRuntimeOptions
        {
            Node = new LakonaGameNodeOptions { Id = "readiness" },
            Endpoints = [new LakonaGameEndpointOptions
            {
                Transport = "websocket", Serializer = "json", Host = "127.0.0.1",
                Port = 20000, Path = "/ws", RpcServices = ["login"]
            }]
        };
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(settings.ToClusterOptions());
        services.AddSingleton(new LakonaHealthReadinessState(AssemblyPath("v1")));
        services.AddSingleton(new LakonaGameRuntimeValidator());
        services.AddSingleton<IHotfixManager>(fixture.Runtime);
        services.AddSingleton<DistributedWorkAdmissionGate>();
        services.AddLakonaGameHealth();
        await using var root = services.BuildServiceProvider();
        var gate = root.GetRequiredService<DistributedWorkAdmissionGate>();
        gate.Open();
        root.GetRequiredService<LakonaServerReadinessState>().MarkReady();
        var ready = LakonaHealthHttpRoutes.Ready(root.GetRequiredService<LakonaGameReadinessEvaluator>());

        var accessor = (IHotfixRuntimeAccessor)fixture.Runtime;
        using var oldRequest = accessor.AcquireCurrent();
        await CheckMissingAsync("v1", readyWithoutFile: false);
        var entered = participant.BlockNextActivation();
        var pending = admin.ActivateAsync(new("v2", "v1", null), Token);
        try
        {
            await entered.WaitAsync(TimeSpan.FromSeconds(5), Token);
            var status = await admin.GetStatusAsync(Token);
            Assert.Equal("v2", status.CurrentPointerVersion);
            Assert.Equal("v1", status.LoadedVersion);
            await CheckMissingAsync("v1", readyWithoutFile: false);
            await CheckMissingAsync("v2", readyWithoutFile: true);
        }
        finally { participant.ReleaseActivation(); }
        await pending;

        fixture.Runtime.Reloaded += (_, _) => throw new InvalidOperationException("Observer failed.");
        var warning = await admin.ActivateAsync(new("v3", "v2", null), Token);
        Assert.Equal("SucceededWithWarnings", warning.LastReloadStatus);
        Assert.Equal("v1", accessor.Current.SourceVersion);
        Assert.Equal("v3", fixture.Runtime.Current.Version);
        await CheckMissingAsync("v1", readyWithoutFile: true);
        await CheckMissingAsync("v2", readyWithoutFile: true);
        await CheckMissingAsync("v3", readyWithoutFile: false);

        var rejecting = participant.BlockNextActivation();
        var rollback = admin.RollbackAsync(Token);
        try { await rejecting.WaitAsync(TimeSpan.FromSeconds(5), Token); }
        finally { participant.RejectActivation(); }
        await Assert.ThrowsAsync<HotfixAdminException>(() => rollback);
        Assert.Equal("Failed", (await admin.GetStatusAsync(Token)).LastReloadStatus);
        await CheckMissingAsync("v3", readyWithoutFile: false);
        await CheckMissingAsync("v2", readyWithoutFile: true);
        await admin.RollbackAsync(Token);
        await CheckMissingAsync("v2", readyWithoutFile: false);
        await CheckMissingAsync("v3", readyWithoutFile: true);

        string AssemblyPath(string version) =>
            Path.Combine(fixture.Store.VersionDirectory(version), "Server.Hotfix.dll");

        async Task CheckMissingAsync(string version, bool readyWithoutFile)
        {
            var path = AssemblyPath(version);
            File.Move(path, path + ".saved");
            try { await CheckResponseAsync(readyWithoutFile); }
            finally { File.Move(path + ".saved", path); }
            await CheckResponseAsync(true);
        }

        async Task CheckResponseAsync(bool expectedReady)
        {
            var result = await ready.HandleAsync(new("GET", ready.Path, true, true), Token);
            Assert.Equal(expectedReady ? 200 : 503, result.StatusCode);
            using var document = JsonDocument.Parse(result.Body);
            var codes = document.RootElement.GetProperty("diagnostics").EnumerateArray()
                .Select(item => item.GetProperty("code").GetString()).ToArray();
            if (!expectedReady) Assert.Equal("LAKONA10071", Assert.Single(codes));
            else Assert.DoesNotContain("LAKONA10071", codes);
            Assert.True(gate.IsOpen);
        }
    }
}
