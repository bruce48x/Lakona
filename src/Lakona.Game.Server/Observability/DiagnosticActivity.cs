using System.Diagnostics;

namespace Lakona.Game.Server.Observability;

internal readonly struct DiagnosticActivity : IDisposable
{
    private readonly Activity? activity;
    private readonly Activity? parent;

    private DiagnosticActivity(Activity? activity, Activity? parent)
    {
        this.activity = activity;
        this.parent = parent;
    }

    public static DiagnosticActivity Start(ActivitySource source, string operation)
    {
        if (!source.HasListeners()) return default;
        var parent = Activity.Current;
        try { return new(source.StartActivity(operation, ActivityKind.Internal), parent); }
        catch (Exception)
        {
            // ActivityStarted may fail after the new activity became current.
            Restore(parent);
            return default;
        }
    }

    public void SetTag(string key, string value) => activity?.SetTag(key, value);

    public void Dispose()
    {
        if (activity is null) return;
        try { activity.Dispose(); }
        catch (Exception)
        {
            // A throwing ActivityStopped listener can interrupt context restoration.
            Restore(parent);
        }
    }

    private static void Restore(Activity? parent)
    {
        if (!ReferenceEquals(Activity.Current, parent))
            DiagnosticSink.Write(parent, static previous => Activity.Current = previous);
    }
}
