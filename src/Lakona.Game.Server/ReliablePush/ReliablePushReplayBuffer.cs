using Lakona.Game.Server.Sessions;

namespace Lakona.Game.Server.ReliablePush;

internal interface IReliablePushReplayBuffer
{
    ValueTask<long?> TryPublishAsync(GameSessionKey session, string kind, object payload, Func<ValueTask<bool>> canPublish,
        Func<ReliablePushRecord, ValueTask> deliver, CancellationToken cancellationToken = default,
        long retainedBytes = 0);

    bool CanReplayFrom(GameSessionKey session, long cursor);

    ValueTask<bool> TryReplayAsync(GameSessionKey session, Func<ValueTask<long?>> getPendingCursor,
        Func<ReliablePushRecord, ValueTask> deliver,
        Func<ValueTask>? onReplayed = null, CancellationToken cancellationToken = default);

    ValueTask RemoveAsync(GameSessionKey session, CancellationToken cancellationToken = default);
}

// Serial is per session and spans delivery. The shared lock only protects indexes and
// byte accounting. No callback, serializer, socket write or wait runs under that lock.
internal sealed class ReliablePushReplayBuffer : IReliablePushReplayBuffer
{
    private readonly int _maxRecords;
    private readonly long _maxSessionBytes;
    private readonly long _maxProcessBytes;
    private readonly Lock _gate = new();
    private readonly Dictionary<GameSessionKey, StreamState> _streams = [];
    private readonly LinkedList<ReliablePushRecord> _oldestFirst = [];
    private long _bytes;
    private long _pinnedBytes;

    public ReliablePushReplayBuffer(ReliablePushOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        // A stream's accounting and eviction must always use the same limits.
        _maxRecords = options.MaxPendingPerSession;
        _maxSessionBytes = options.MaxPendingBytesPerSession;
        _maxProcessBytes = options.MaxPendingBytesPerProcess;
        if (_maxRecords <= 0 || _maxSessionBytes <= 0 || _maxProcessBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Reliable push retention limits must be positive.");
    }

    public async ValueTask<long?> TryPublishAsync(GameSessionKey session, string kind, object payload, Func<ValueTask<bool>> canPublish,
        Func<ReliablePushRecord, ValueTask> deliver, CancellationToken cancellationToken = default,
        long retainedBytes = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(canPublish);
        ArgumentNullException.ThrowIfNull(deliver);
        ArgumentOutOfRangeException.ThrowIfNegative(retainedBytes);
        var size = checked(128 + retainedBytes);
        cancellationToken.ThrowIfCancellationRequested();
        using var reference = ReferenceStream(session);
        var stream = reference.Stream;
        await stream.Serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Removal also takes Serial. The registry decides eligibility *inside*
            // this turn, after encoding and any earlier delivery or replay. A stale
            // publication must not allocate a sequence or change any history.
            if (stream.Removed || !await canPublish().ConfigureAwait(false)) return null;
            ReliablePushRecord record;
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                record = new ReliablePushRecord(session, checked(++stream.Last), kind, payload, size);
                Append(stream, record);
            }

            // A message which cannot fit in history still owns its live delivery.
            try { await deliver(record).ConfigureAwait(false); }
            finally { lock (_gate) Unpin(record); }
            return record.Sequence;
        }
        finally { stream.Serial.Release(); }
    }

    public bool CanReplayFrom(GameSessionKey session, long cursor)
    {
        lock (_gate)
            return _streams.TryGetValue(session, out var stream) ? stream.Covers(cursor) : cursor == 0;
    }

    public async ValueTask<bool> TryReplayAsync(GameSessionKey session, Func<ValueTask<long?>> getPendingCursor,
        Func<ReliablePushRecord, ValueTask> deliver, Func<ValueTask>? onReplayed = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(getPendingCursor);
        ArgumentNullException.ThrowIfNull(deliver);
        cancellationToken.ThrowIfCancellationRequested();
        // Even empty recovery must serialize opening the gate with the first live publication.
        using var reference = ReferenceStream(session);
        var stream = reference.Stream;
        await stream.Serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A preceding confirmation may have opened live delivery. In that
            // case the old handshake cursor no longer describes a replay.
            stream.EnsureActive();
            var pending = await getPendingCursor().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (pending is not { } cursor) return true;
            ReliablePushRecord[] suffix;
            lock (_gate)
            {
                if (!stream.Covers(cursor)) return false;
                suffix = new ReliablePushRecord[checked((int)(stream.Last - cursor))];
                var index = 0;
                foreach (var node in stream.History)
                {
                    if (node.Value.Sequence <= cursor) continue;
                    suffix[index++] = node.Value;
                    Pin(node.Value);
                }
            }
            try
            {
                foreach (var record in suffix)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await deliver(record).ConfigureAwait(false);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (onReplayed is not null) await onReplayed().ConfigureAwait(false);
                return true;
            }
            finally
            {
                lock (_gate)
                    foreach (var record in suffix) Unpin(record);
            }
        }
        finally { stream.Serial.Release(); }
    }

    public async ValueTask RemoveAsync(GameSessionKey session, CancellationToken cancellationToken = default)
    {
        StreamState? stream;
        lock (_gate)
            if (!_streams.TryGetValue(session, out stream)) return;

        await stream.Serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (stream.Removed) return;
                stream.Removed = true;
                _streams.Remove(session);
                while (stream.History.Count != 0) EvictFirst(stream);
            }
        }
        finally { stream.Serial.Release(); }
    }

    internal int StreamCount { get { lock (_gate) return _streams.Count; } }

    private StreamReference ReferenceStream(GameSessionKey session)
    {
        lock (_gate)
        {
            if (!_streams.TryGetValue(session, out var stream))
                _streams.Add(session, stream = new StreamState());
            stream.References++;
            return new StreamReference(this, session, stream);
        }
    }

    private readonly struct StreamReference(ReliablePushReplayBuffer owner, GameSessionKey key, StreamState stream) : IDisposable
    {
        public StreamState Stream => stream;

        public void Dispose()
        {
            // Count waiters too. An empty lane coordinates concurrent first delivery
            // and replay, but a rejected/canceled operation must not leave it behind.
            lock (owner._gate)
            {
                if (--stream.References != 0 || stream.Removed || stream.Last != 0) return;
                stream.Removed = true;
                owner._streams.Remove(key);
            }
        }
    }

    private void Append(StreamState stream, ReliablePushRecord record)
    {
        // History must always be a contiguous suffix. An oversized record advances
        // the floor to its own sequence without flushing other sessions.
        if (record.Bytes > _maxSessionBytes ||
            record.Bytes > _maxProcessBytes - _pinnedBytes)
        {
            while (stream.History.Count != 0) EvictFirst(stream);
            return;
        }

        while (stream.History.Count >= _maxRecords ||
               stream.Bytes > _maxSessionBytes - record.Bytes)
            EvictFirst(stream);
        while (_bytes > _maxProcessBytes - record.Bytes)
            EvictFirst(_streams[_oldestFirst.First!.Value.Session]);

        stream.History.Enqueue(_oldestFirst.AddLast(record));
        record.Retained = true;
        stream.Bytes += record.Bytes;
        _bytes += record.Bytes;
        Pin(record);
    }

    private void EvictFirst(StreamState stream)
    {
        var node = stream.History.Dequeue();
        _oldestFirst.Remove(node);
        var record = node.Value;
        stream.Bytes -= record.Bytes;
        record.Retained = false;
        if (!record.Pinned) _bytes -= record.Bytes;
    }

    private void Pin(ReliablePushRecord record)
    {
        record.Pinned = true;
        _pinnedBytes += record.Bytes;
    }

    private void Unpin(ReliablePushRecord record)
    {
        if (!record.Pinned) return;
        record.Pinned = false;
        _pinnedBytes -= record.Bytes;
        if (!record.Retained) _bytes -= record.Bytes;
    }

    private sealed class StreamState
    {
        public readonly SemaphoreSlim Serial = new(1, 1);
        public readonly Queue<LinkedListNode<ReliablePushRecord>> History = new();
        public int References;
        public long Last;
        public long Bytes;
        public bool Removed;

        public bool Covers(long cursor) => cursor >= Last - History.Count && cursor <= Last;

        public void EnsureActive()
        {
            if (Removed) throw new InvalidOperationException("Reliable push session was removed.");
        }
    }
}

internal sealed class ReliablePushRecord(GameSessionKey session, long sequence, string kind, object payload, long bytes)
{
    public GameSessionKey Session { get; } = session;
    public long Sequence { get; } = sequence;
    public string Kind { get; } = kind;
    public object Payload { get; } = payload;
    internal long Bytes { get; } = bytes;
    // Another stream can evict this entry while the delivery callback is running.
    internal volatile bool Retained;
    internal bool Pinned;
}
