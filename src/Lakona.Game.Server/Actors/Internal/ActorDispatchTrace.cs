using System.Diagnostics;
using Lakona.Game.Server.Observability;

namespace Lakona.Game.Server.Actors.Internal;

/// <summary>Isolates listener failures, including partial changes to Activity.Current.</summary>
internal readonly struct ActorDispatchTrace : IDisposable
{
    private const string Operation = "Lakona.Actor.Actor.Dispatch";
    private readonly Activity? activity;
    private readonly Activity? parent;

    private ActorDispatchTrace(Activity? activity, Activity? parent)
    {
        this.activity = activity;
        this.parent = parent;
    }

    internal static ActorDispatchTrace Start(ActorMailboxEntry entry, Type actorType)
    {
        var previous = Activity.Current;
        try
        {
            var source = LakonaActorDiagnostics.ActivitySource;
            var current = entry.ParentActivityContext.TraceId != default
                ? source.StartActivity(Operation, ActivityKind.Internal, entry.ParentActivityContext)
                : source.StartActivity(Operation, ActivityKind.Internal);
            if (current is null) return default;
            current.SetTag("lakona.game.actor.type", actorType.FullName ?? actorType.Name);
            current.SetTag("lakona.game.actor.message.type", entry.Work.MessageType);
            current.SetTag("lakona.game.actor.message.kind", entry.Response is null ? "send" : "call");
            return new ActorDispatchTrace(current, previous);
        }
        catch (Exception)
        {
            // ActivityStarted can throw after the new activity became current.
            var interrupted = Activity.Current;
            if (!ReferenceEquals(previous, interrupted))
            {
                if (interrupted is { OperationName: Operation })
                    DiagnosticSink.Write(interrupted, static current => current.Dispose());
                Restore(previous);
            }
            return default;
        }
    }

    internal void Finish(Exception? error)
    {
        if (activity is null) return;
        DiagnosticSink.Write((activity, error), static state =>
        {
            state.activity.SetStatus(state.error is null ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
            if (state.error is not null) state.activity.SetTag("exception.type", state.error.GetType().FullName);
        });
    }

    internal void Slow(TimeSpan elapsed)
    {
        if (activity is null) return;
        DiagnosticSink.Write((activity, elapsed), static state =>
        {
            state.activity.AddEvent(new ActivityEvent("Lakona.Game.Actor.SlowMessage",
                tags: new ActivityTagsCollection
                {
                    ["lakona.game.actor.slow_message.elapsed_ms"] = state.elapsed.TotalMilliseconds
                }));
            state.activity.SetTag("lakona.game.actor.slow_message", true);
            state.activity.SetTag("lakona.game.actor.slow_message.elapsed_ms", state.elapsed.TotalMilliseconds);
        });
    }

    public void Dispose()
    {
        if (activity is null) return;
        DiagnosticSink.Write(activity, static current => current.Dispose());
        Restore(parent);
    }

    private static void Restore(Activity? previous)
    {
        if (!ReferenceEquals(Activity.Current, previous))
            DiagnosticSink.Write(previous, static value => Activity.Current = value);
    }
}
