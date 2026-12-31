namespace Lakona.Game.Server.Observability;

// Use only for a single synchronous diagnostic emission. Keep the operation
// being observed, including any state changes and cleanup, outside this boundary.
internal static class DiagnosticSink
{
    public static void Write(Action emit) => Write(emit, static write => write());

    public static void Write<T>(T state, Action<T> emit)
    {
        try { emit(state); }
        catch (Exception)
        {
            // Providers and listeners are application code. Logging their failure
            // here could recursively call the same failing provider.
        }
    }
}
