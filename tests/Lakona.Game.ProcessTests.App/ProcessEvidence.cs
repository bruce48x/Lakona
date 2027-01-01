using System.Diagnostics;
using System.Text.Json;
using Lakona.Game.Cluster;
using Lakona.Game.Server.Actors;
using Lakona.Game.Server.Hosting;
using Microsoft.Extensions.Hosting;

namespace Lakona.Game.ProcessTests.App;

// Test infrastructure only. One append-only journal per OS process, flushed
// before a barrier can be observed by the driver. Stopwatch is system-wide
// on the same machine, so intervals can be compared across these processes.
public static class ProcessEvidence
{
    private static readonly object Gate = new();
    public static string Root => Environment.GetEnvironmentVariable("PROBE_DIRECTORY")
        ?? throw new InvalidOperationException("PROBE_DIRECTORY is required.");

    public static void Write(string kind, object value)
    {
        lock (Gate)
        {
            File.AppendAllText(Path.Combine(Root, "events.jsonl"), JsonSerializer.Serialize(new
            {
                Kind = kind, Ticks = Stopwatch.GetTimestamp(), Pid = Environment.ProcessId, Value = value
            }) + Environment.NewLine);
        }
    }

    public static async Task WaitAsync(string barrier, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        while (!File.Exists(Path.Combine(Root, "release-" + barrier)))
            await Task.Delay(20, budget.Token);
    }
}

// The ordinary host invokes this observer after the framework has attempted
// its drain and again after all reverse-order cleanup has been attempted.
internal sealed class ObservedShutdown(ClusterShutdownStatus shutdown) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken token) => Task.CompletedTask;
    public Task StartAsync(CancellationToken token) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken token) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken token) => Record("drain-result");
    public Task StopAsync(CancellationToken token) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken token) => Record("withdrawal-result");

    private Task Record(string name)
    {
        var result = shutdown.Current;
        if (name == "withdrawal-result")
            ProcessEvidence.Write("shutdown-reason", new { Reason = result.Reason.ToString() });
        ProcessEvidence.Write(name, new
        {
            result.AdmissionClosed,
            Drain = result.Drain.ToString(),
            Stopping = result.Stopping.ToString(),
            Dead = result.Dead.ToString()
        });
        return Task.CompletedTask;
    }
}

internal sealed class ObservedDirectory(IActorDirectory inner) : IActorDirectory
{
    public ValueTask<ActorDirectoryRecord?> ResolveAsync(ActorId id, CancellationToken token = default) =>
        inner.ResolveAsync(id, token);

    public ValueTask<ActorActivationAcquireResult> AcquireAsync(
        ActorId id, NodeReference owner, ActorActivationId activation, CancellationToken token = default) =>
        inner.AcquireAsync(id, owner, activation, token);

    public ValueTask<bool> ReleaseAsync(ActorId id, ActorActivationId activation, CancellationToken token = default) =>
        inner.ReleaseAsync(id, activation, token);

    public async ValueTask<bool> ReleaseClaimAsync(
        ActorId id, NodeReference owner, ActorActivationId activation, CancellationToken token = default)
    {
        var incarnation = owner.Incarnation.Value.ToString("N");
        ProcessEvidence.Write("release-enter", new { Actor = id.Value, Incarnation = incarnation, Activation = activation.ToString() });
        var released = await inner.ReleaseClaimAsync(id, owner, activation, token);
        ProcessEvidence.Write("release-exit", new { Actor = id.Value, Incarnation = incarnation, Activation = activation.ToString(), Released = released });
        return released;
    }
}
