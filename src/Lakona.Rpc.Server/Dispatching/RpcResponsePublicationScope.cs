using System.ComponentModel;

namespace Lakona.Rpc.Server;

/// <summary>Framework cooperation boundary for publications which must precede a request's response.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class RpcResponsePublicationScope : IDisposable
{
    private static readonly AsyncLocal<RpcResponsePublicationScope?> Ambient = new();
    private readonly RpcResponsePublicationScope? _previous;
    private readonly string _connectionId;
    private readonly object _gate = new();
    private Queue<Func<string, CancellationToken, ValueTask>>? _publications;
    private bool _closed;

    /// <summary>The identity shared with this request's admission gates, if any.</summary>
    public RpcSessionRequestGateContext? Admission { get; }

    /// <summary>True once the handler has stopped registering work for this response.</summary>
    public bool IsClosed { get { lock (_gate) return _closed; } }

    public static RpcResponsePublicationScope? Capture() => Ambient.Value;

    public static IDisposable Attach(RpcResponsePublicationScope? scope)
    {
        var previous = Ambient.Value;
        Ambient.Value = scope;
        return new Attachment(previous);
    }

    internal RpcResponsePublicationScope(string connectionId, RpcSessionRequestGateContext? admission = null)
    {
        _connectionId = connectionId;
        Admission = admission;
        _previous = Ambient.Value;
        Ambient.Value = this;
    }

    public static void Register(Func<string, CancellationToken, ValueTask> publication)
    {
        ArgumentNullException.ThrowIfNull(publication);
        var scope = Ambient.Value;
        if (scope is null) return;
        lock (scope._gate)
        {
            // Detached work outliving its request cannot extend that request's response boundary.
            if (!scope._closed) (scope._publications ??= new()).Enqueue(publication);
        }
    }

    internal async ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        var pending = Close();
        if (pending is null) return;
        try
        {
            while (pending.TryDequeue(out var publication))
                await publication(_connectionId, cancellationToken).ConfigureAwait(false);
        }
        finally { pending.Clear(); }
    }

    // The caller takes sole ownership of the callbacks. Neither an escaped
    // scope nor its disposal can hold or disrupt an in-progress wait.
    private Queue<Func<string, CancellationToken, ValueTask>>? Close()
    {
        lock (_gate)
        {
            _closed = true;
            var pending = _publications;
            _publications = null;
            return pending;
        }
    }

    public void Dispose()
    {
        Close();
        Ambient.Value = _previous;
    }

    private sealed class Attachment(RpcResponsePublicationScope? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
