using System.Collections.Concurrent;
using Lakona.Game.Server.Actors.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lakona.Game.Server.Actors;

internal sealed partial class ActorActivationCatalog :
    IActorRuntime,
    IActorActivationDispatcher,
    IActorActivationSnapshotSource,
    IActorActivationLifecycle,
    IDisposable,
    IAsyncDisposable
{
    private static readonly AsyncLocal<ActorTurnScope?> CurrentTurn = new();

    private readonly ConcurrentDictionary<ActorId, ActorCell> _actors = new();
    private readonly AsyncLocal<ActorCallContext?> _currentCallContext = new();
    private readonly object _disposeGate = new();
    private readonly IServiceProvider _services;
    private readonly ActorRuntimeOptions _options;
    private readonly ActorRuntimeDiagnosticsPublisher _diagnostics;
    private Task? _disposeTask;
    private Task? _drainTask;
    private readonly CancellationTokenSource _draining = new();
    private int _disposeState;

    private bool TryGetLocalActor(ActorId actorId, out Type actorType, out ActorActivationState state)
    {
        ThrowIfDisposed();
        if (_actors.TryGetValue(actorId, out var cell))
        {
            actorType = cell.ActorType;
            state = cell.GetActivationState();
            return true;
        }

        actorType = typeof(IActor);
        state = ActorActivationState.Invalid;
        return false;
    }

    private bool IsExactLocalActor(ActorId actorId, object actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ThrowIfDisposed();
        return _actors.TryGetValue(actorId, out var cell) && ReferenceEquals(cell.Actor, actor);
    }

    private void KeepLocalAdmissionClosed(Type actorType, ActorId actorId, object actor)
    {
        ArgumentNullException.ThrowIfNull(actorType);
        ArgumentNullException.ThrowIfNull(actor);
        if (Volatile.Read(ref _disposeState) == 0
            && _actors.TryGetValue(actorId, out var cell)
            && cell.ActorType == actorType
            && ReferenceEquals(cell.Actor, actor))
        {
            cell.BeginStopping();
        }
    }

    private async ValueTask InvokeLocalAsync(
        Type actorType,
        ActorId actorId,
        Func<object, CancellationToken, ValueTask> callback,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actorType);
        ArgumentNullException.ThrowIfNull(callback);
        ThrowIfDisposed();

        var cell = GetRequiredCell(actorType, actorId, nameof(InvokeLocalAsync));
        await cell.InvokeLifecycleAsync(
            static async (actor, state, ct) =>
            {
                var callback = (Func<object, CancellationToken, ValueTask>)state;
                await callback(actor, ct).ConfigureAwait(false);
                return null;
            },
            callback,
            cancellationToken).ConfigureAwait(false);
    }

    private ValueTask OpenLocalAdmissionAsync(
        Type actorType,
        ActorId actorId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        GetRequiredCell(actorType, actorId, nameof(OpenLocalAdmissionAsync)).OpenAdmission();
        return default;
    }

    private async ValueTask<ActorHostingLocalCreateResult> ReserveLocalAsync(
        Type actorType,
        ActorId actorId,
        ActorDirectoryRecord? directoryRecord,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actorType);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if (_actors.TryGetValue(actorId, out var existing))
        {
            return IsExactActorType(existing.ActorType, actorType)
                ? new ActorHostingLocalCreateResult(
                    ActorHostingLocalCreateStatus.AlreadyExistsSameType,
                    actorId,
                    actorType)
                : new ActorHostingLocalCreateResult(
                    ActorHostingLocalCreateStatus.AlreadyExistsDifferentType,
                    actorId,
                    actorType,
                    existing.ActorType);
        }

        var cell = CreateCell(actorType, actorId, directoryRecord);
        bool added;
        lock (_disposeGate)
        {
            if (_disposeState != 0 || _draining.IsCancellationRequested)
            {
                added = false;
            }
            else
            {
                added = _actors.TryAdd(actorId, cell);
            }
        }

        if (!added)
        {
            cell.RequestStop();
            await cell.Completion.ConfigureAwait(false);
            ThrowIfDisposed();
            if (_draining.IsCancellationRequested)
                throw new InvalidOperationException("The Actor activation catalog is draining.");
            if (_actors.TryGetValue(actorId, out existing))
            {
                return IsExactActorType(existing.ActorType, actorType)
                    ? new ActorHostingLocalCreateResult(
                        ActorHostingLocalCreateStatus.AlreadyExistsSameType,
                        actorId,
                        actorType)
                    : new ActorHostingLocalCreateResult(
                        ActorHostingLocalCreateStatus.AlreadyExistsDifferentType,
                        actorId,
                        actorType,
                        existing.ActorType);
            }

            throw new InvalidOperationException($"Actor id '{actorId.Value}' could not be reserved.");
        }

        return new ActorHostingLocalCreateResult(
            ActorHostingLocalCreateStatus.Created,
            actorId,
            actorType);
    }

    private async ValueTask ActivateLocalAsync(
        Type actorType,
        ActorId actorId,
        CancellationToken cancellationToken)
    {
        var cell = GetRequiredCell(actorType, actorId, nameof(ActivateLocalAsync));
        try
        {
            await cell.EnsureActivatedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Keep the failed activation quarantined until its Directory claim
            // is confirmed released. This same catalog entry remains the
            // recovery evidence if cleanup cannot be confirmed.
            cell.BeginStopping();
            throw;
        }
    }

    private async ValueTask<ActorHostingLocalDestroyResult> DestroyLocalAsync(
        Type actorType,
        ActorId actorId,
        TimeSpan drainTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actorType);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if (!_actors.TryGetValue(actorId, out var cell))
        {
            return new ActorHostingLocalDestroyResult(ActorHostingLocalDestroyStatus.NotFound, actorId, actorType);
        }

        if (!IsExactActorType(cell.ActorType, actorType))
        {
            return new ActorHostingLocalDestroyResult(
                ActorHostingLocalDestroyStatus.TypeMismatch,
                actorId,
                actorType,
                cell.ActorType);
        }

        var timedOut = await StopCoreAsync(actorId, drainTimeout).ConfigureAwait(false);
        return timedOut
            ? new ActorHostingLocalDestroyResult(ActorHostingLocalDestroyStatus.TimedOut, actorId, actorType)
            : new ActorHostingLocalDestroyResult(ActorHostingLocalDestroyStatus.Destroyed, actorId, actorType);
    }

    private async ValueTask<ActorHostingLocalRetireResult> RetireLocalAsync(
        Type actorType,
        ActorId actorId,
        TimeSpan drainTimeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actorType);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if (!_actors.TryGetValue(actorId, out var cell))
            return new(ActorHostingLocalRetireStatus.NotFound, actorId, actorType);
        if (!IsExactActorType(cell.ActorType, actorType))
            return new(ActorHostingLocalRetireStatus.TypeMismatch, actorId, actorType, cell.ActorType);

        // A timeout keeps the exact retired cell reserved. A later Destroy retry
        // must prove lifecycle completion before Actor Location can be released.
        var retired = await cell.RetireAsync(drainTimeout, cancellationToken).ConfigureAwait(false);
        return new(
            retired ? ActorHostingLocalRetireStatus.Retired : ActorHostingLocalRetireStatus.TimedOut,
            actorId,
            actorType);
    }

    public ValueTask TellAsync<TActor>(
        ActorId id,
        Func<TActor, CancellationToken, ValueTask> message,
        CancellationToken cancellationToken = default)
        where TActor : class, IActor
        => TellAsync(id, message, cancellationToken, admission: null);

    internal async ValueTask TellAsync<TActor>(
        ActorId id,
        Func<TActor, CancellationToken, ValueTask> message,
        CancellationToken cancellationToken,
        ActorWorkAdmission? admission)
        where TActor : class, IActor
    {
        ArgumentNullException.ThrowIfNull(message);

        var cell = GetRequiredActiveCell(typeof(TActor), id, nameof(TellAsync));
        await cell.InvokeAsync(
            static async (actor, state, ct) =>
            {
                var callback = (Func<TActor, CancellationToken, ValueTask>)state;
                await callback((TActor)actor, ct).ConfigureAwait(false);
                return null;
            },
            message,
            cancellationToken, admission).ConfigureAwait(false);
    }

    public ActorTellResult TryTell<TActor>(
        ActorId id,
        Func<TActor, CancellationToken, ValueTask> message,
        CancellationToken cancellationToken = default)
        where TActor : class, IActor =>
        TryTell(id, message, cancellationToken, admission: null);

    internal ActorTellResult TryTell<TActor>(
        ActorId id,
        Func<TActor, CancellationToken, ValueTask> message,
        CancellationToken cancellationToken,
        ActorWorkAdmission? admission)
        where TActor : class, IActor
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!TryGetCell(typeof(TActor), id, out var cell))
        {
            return ActorTellResult.ActorNotFound;
        }

        return cell.TryInvoke(
            static async (actor, state, ct) =>
            {
                var callback = (Func<TActor, CancellationToken, ValueTask>)state;
                await callback((TActor)actor, ct).ConfigureAwait(false);
                return null;
            },
            message,
            cancellationToken, admission);
    }

    public ValueTask<TResult> AskAsync<TActor, TResult>(
        ActorId id,
        Func<TActor, CancellationToken, ValueTask<TResult>> message,
        CancellationToken cancellationToken = default)
        where TActor : class, IActor
        => AskAsync(id, message, cancellationToken, admission: null);

    internal async ValueTask<TResult> AskAsync<TActor, TResult>(
        ActorId id,
        Func<TActor, CancellationToken, ValueTask<TResult>> message,
        CancellationToken cancellationToken,
        ActorWorkAdmission? admission)
        where TActor : class, IActor
    {
        ArgumentNullException.ThrowIfNull(message);

        var cell = GetRequiredActiveCell(typeof(TActor), id, nameof(AskAsync));
        var result = await cell.InvokeAsync(
            static async (actor, state, ct) =>
            {
                var callback = (Func<TActor, CancellationToken, ValueTask<TResult>>)state;
                return await callback((TActor)actor, ct).ConfigureAwait(false);
            },
            message,
            cancellationToken, admission).ConfigureAwait(false);

        return result is TResult typedResult
            ? typedResult
            : result is null && default(TResult) is null
                ? default!
                : throw new InvalidOperationException($"Actor call returned an invalid result for '{typeof(TResult).FullName}'.");
    }

    public async ValueTask<object?> AskAsync(
        Type actorType,
        ActorId id,
        Func<IActor, CancellationToken, ValueTask<object?>> message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actorType);
        ArgumentNullException.ThrowIfNull(message);

        var cell = GetRequiredActiveCell(actorType, id, nameof(AskAsync));
        return await cell.InvokeAsync(
            static async (actor, state, ct) =>
            {
                var callback = (Func<IActor, CancellationToken, ValueTask<object?>>)state;
                return await callback(actor, ct).ConfigureAwait(false);
            },
            message,
            cancellationToken).ConfigureAwait(false);
    }

    async ValueTask<object?> IActorActivationDispatcher.AskExactAsync(
        Type actorType,
        ActorId id,
        ActorActivationId activationId,
        Func<IActor, CancellationToken, ValueTask<object?>> message,
        CancellationToken cancellationToken,
        ActorWorkAdmission? admission,
        ActorAdmissionDeadline deadline)
    {
        ArgumentNullException.ThrowIfNull(actorType);
        ArgumentNullException.ThrowIfNull(message);

        var cell = GetRequiredExactCell(
            actorType,
            id,
            activationId,
            nameof(IActorActivationDispatcher.AskExactAsync));
        return await cell.InvokeAsync(
            static async (actor, state, ct) =>
            {
                var callback = (Func<IActor, CancellationToken, ValueTask<object?>>)state;
                return await callback(actor, ct).ConfigureAwait(false);
            },
            message,
            cancellationToken, admission, deadline).ConfigureAwait(false);
    }

    ActorTellResult IActorActivationDispatcher.TryTellExact(
        Type actorType,
        ActorId id,
        ActorActivationId activationId,
        Func<IActor, CancellationToken, ValueTask> message,
        CancellationToken cancellationToken,
        ActorWorkAdmission? admission,
        ActorAdmissionDeadline deadline)
    {
        ArgumentNullException.ThrowIfNull(actorType);
        ArgumentNullException.ThrowIfNull(message);

        if (!TryGetExactCell(actorType, id, activationId, out var cell))
            return ActorTellResult.ActorUnavailable;

        return cell.TryInvoke(
            static async (actor, state, ct) =>
            {
                var callback = (Func<IActor, CancellationToken, ValueTask>)state;
                await callback(actor, ct).ConfigureAwait(false);
                return null;
            },
            message,
            cancellationToken, admission, deadline);
    }

    public async ValueTask TellAsync(
        Type actorType,
        ActorId id,
        Func<IActor, CancellationToken, ValueTask> message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actorType);
        ArgumentNullException.ThrowIfNull(message);

        var cell = GetRequiredActiveCell(actorType, id, nameof(TellAsync));
        await cell.InvokeAsync(
            static async (actor, state, ct) =>
            {
                var callback = (Func<IActor, CancellationToken, ValueTask>)state;
                await callback(actor, ct).ConfigureAwait(false);
                return null;
            },
            message,
            cancellationToken).ConfigureAwait(false);
    }

    public ActorTellResult TryTell(
        Type actorType,
        ActorId id,
        Func<IActor, CancellationToken, ValueTask> message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actorType);
        ArgumentNullException.ThrowIfNull(message);

        if (!TryGetCell(actorType, id, out var cell))
        {
            return ActorTellResult.ActorNotFound;
        }

        return cell.TryInvoke(
            static async (actor, state, ct) =>
            {
                var callback = (Func<IActor, CancellationToken, ValueTask>)state;
                await callback(actor, ct).ConfigureAwait(false);
                return null;
            },
            message,
            cancellationToken);
    }

    public bool TryGetMailboxMetrics(ActorId id, out ActorMailboxMetrics metrics)
    {
        ThrowIfDisposed();
        if (_actors.TryGetValue(id, out var cell))
        {
            metrics = cell.GetMailboxMetrics();
            return true;
        }

        metrics = default;
        return false;
    }

    public ActorState GetState(ActorId id)
    {
        ThrowIfDisposed();
        if (_actors.TryGetValue(id, out var cell))
        {
            return cell.GetState();
        }

        return ActorState.Dead;
    }

    internal ActorActivationState GetActivationState(ActorId id)
    {
        ThrowIfDisposed();
        return _actors.TryGetValue(id, out var cell)
            ? cell.GetActivationState()
            : ActorActivationState.Invalid;
    }

    IReadOnlyList<ActorDirectoryRecord> IActorActivationSnapshotSource.CaptureRecoveryClaims() =>
        _actors.Values
            .Where(static cell => cell.GetActivationState() != ActorActivationState.Invalid)
            .Select(static cell => cell.DirectoryRecord)
            .Where(static record => record is not null)
            .Cast<ActorDirectoryRecord>()
            .ToArray();

    int IActorActivationSnapshotSource.ActiveCount => _actors.Values.Count(static cell =>
        cell.DirectoryRecord is not null
        && cell.GetActivationState() != ActorActivationState.Invalid);

    public ActorRuntimeDiagnosticsSnapshot GetDiagnosticsSnapshot()
    {
        ThrowIfDisposed();
        var actors = new List<ActorDiagnosticsCellSnapshot>();
        foreach (var cell in _actors.Values)
        {
            if (TryCaptureActorDiagnosticsCell(cell, out var actor))
            {
                actors.Add(actor);
            }
        }

        var actorTypes = actors
            .GroupBy(static actor => actor.ActorType)
            .OrderBy(static group => group.Key, StringComparer.Ordinal)
            .Select(static group =>
            {
                var activeCount = 0;
                var mailboxQueuedSum = 0;
                var mailboxQueuedMax = 0;
                long mailboxEnqueuedCount = 0;
                long mailboxEnqueuedMax = 0;
                long mailboxProcessedCount = 0;
                long mailboxProcessedMax = 0;
                long mailboxRejectedCount = 0;
                long mailboxRejectedMax = 0;

                foreach (var actor in group)
                {
                    activeCount++;
                    mailboxQueuedSum += actor.Metrics.QueuedCount;
                    mailboxQueuedMax = Math.Max(mailboxQueuedMax, actor.Metrics.QueuedCount);
                    mailboxEnqueuedCount += actor.Metrics.EnqueuedCount;
                    mailboxEnqueuedMax = Math.Max(mailboxEnqueuedMax, actor.Metrics.EnqueuedCount);
                    mailboxProcessedCount += actor.Metrics.ProcessedCount;
                    mailboxProcessedMax = Math.Max(mailboxProcessedMax, actor.Metrics.ProcessedCount);
                    mailboxRejectedCount += actor.Metrics.RejectedCount;
                    mailboxRejectedMax = Math.Max(mailboxRejectedMax, actor.Metrics.RejectedCount);
                }

                return new ActorTypeDiagnosticsSnapshot(
                    group.Key,
                    activeCount,
                    mailboxQueuedSum,
                    mailboxQueuedMax,
                    mailboxEnqueuedCount,
                    mailboxEnqueuedMax,
                    mailboxProcessedCount,
                    mailboxProcessedMax,
                    mailboxRejectedCount,
                    mailboxRejectedMax);
            })
            .ToArray();

        return new ActorRuntimeDiagnosticsSnapshot(actorTypes);
    }

    private static bool TryCaptureActorDiagnosticsCell(
        ActorCell cell,
        out ActorDiagnosticsCellSnapshot snapshot)
    {
        snapshot = default;

        if (!cell.TryGetState(out var state) || state != ActorState.Active)
        {
            return false;
        }

        if (!cell.TryGetMailboxMetrics(out var metrics))
        {
            return false;
        }

        if (!cell.TryGetState(out state) || state != ActorState.Active)
        {
            return false;
        }

        snapshot = new ActorDiagnosticsCellSnapshot(
            cell.ActorType.FullName ?? cell.ActorType.Name,
            metrics);
        return true;
    }

    public IReadOnlyList<ActorId> GetActiveActorIds(Type actorType)
    {
        ArgumentNullException.ThrowIfNull(actorType);
        ThrowIfDisposed();
        return _actors
            .Where(pair => actorType.IsAssignableFrom(pair.Value.ActorType) && pair.Value.GetActivationState() == ActorActivationState.Valid)
            .Select(static pair => pair.Key)
            .OrderBy(static id => id.Value, StringComparer.Ordinal)
            .ToArray();
    }

    private async ValueTask<bool> StopCoreAsync(ActorId id, TimeSpan drainTimeout)
    {
        if (!_actors.TryGetValue(id, out var cell))
        {
            return false;
        }

        var result = await cell.StopAsync(drainTimeout).ConfigureAwait(false);
        if (result != ActorMailboxStopResult.TimedOut)
        {
            cell.MarkInvalid();
            _actors.TryRemove(new KeyValuePair<ActorId, ActorCell>(id, cell));
            return false;
        }

        _ = RemoveCellWhenCompletedAsync(id, cell);
        return true;
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            if (_disposeTask is null)
            {
                _draining.Cancel();
                _disposeTask = DisposeCoreAsync(_drainTask);
            }

            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync(Task? drain)
    {
        // Only the explicit drain reports lifecycle failures. Disposal must
        // join the current attempt, then stop any remaining mailboxes once.
        if (drain is not null)
            await drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        Volatile.Write(ref _disposeState, 1);
        ActorCell[] cells = _actors.Values.ToArray();
        _actors.Clear();
        foreach (ActorCell cell in cells)
        {
            cell.RequestStop();
        }

        try { await Task.WhenAll(cells.Select(static cell => cell.Completion)).ConfigureAwait(false); }
        finally { _draining.Dispose(); }
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private ActorCell CreateCell(Type actorType, ActorId id, ActorDirectoryRecord? directoryRecord)
    {
        ArgumentNullException.ThrowIfNull(actorType);
        if (!typeof(IActor).IsAssignableFrom(actorType))
        {
            throw new InvalidOperationException($"Actor type '{actorType.FullName}' must implement {typeof(IActor).FullName}.");
        }

        var actor = (IActor)ActivatorUtilities.CreateInstance(_services, actorType);
        var cell = new ActorCell(
            id,
            directoryRecord,
            actor,
            actorType,
            _services,
            this,
            _options,
            _diagnostics,
            GetCurrentCallContext,
            SetCurrentCallContext);
        return cell;
    }

    private ActorCell GetRequiredCell(Type actorType, ActorId id, string methodName)
    {
        ThrowIfDisposed();
        if (TryGetCell(actorType, id, out var cell))
        {
            return cell;
        }

        throw ActorNotFoundException.BeforeDispatch(
            id,
            actorType.Name,
            methodName,
            $"Actor id '{id.Value}' is not active locally.");
    }

    private ActorCell GetRequiredActiveCell(Type actorType, ActorId id, string methodName)
    {
        var cell = GetRequiredCell(actorType, id, methodName);
        if (cell.GetActivationState() == ActorActivationState.Valid)
            return cell;

        throw ActorNotFoundException.BeforeDispatch(
            id,
            actorType.Name,
            methodName,
            $"Actor id '{id.Value}' is not active locally.");
    }

    private ActorCell GetRequiredExactCell(
        Type actorType,
        ActorId id,
        ActorActivationId activationId,
        string methodName)
    {
        var cell = GetRequiredCell(actorType, id, methodName);
        if (cell.GetActivationState() != ActorActivationState.Valid || cell.ActivationId != activationId)
        {
            throw ActorNotFoundException.BeforeDispatch(
                id,
                actorType.Name,
                methodName,
                $"Actor activation '{activationId.Value:D}' is no longer active locally.");
        }

        return cell;
    }

    private bool TryGetExactCell(
        Type actorType,
        ActorId id,
        ActorActivationId activationId,
        out ActorCell cell)
    {
        if (!TryGetCell(actorType, id, out cell!))
            return false;

        return cell.GetActivationState() == ActorActivationState.Valid
            && cell.ActivationId == activationId;
    }

    private bool TryGetCell(Type actorType, ActorId id, out ActorCell cell)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(actorType);
        if (!typeof(IActor).IsAssignableFrom(actorType))
        {
            throw new InvalidOperationException($"Actor type '{actorType.FullName}' must implement {typeof(IActor).FullName}.");
        }

        if (!_actors.TryGetValue(id, out cell!))
        {
            return false;
        }

        if (!IsCompatibleActorType(cell.ActorType, actorType))
        {
            throw new InvalidOperationException(
                $"Actor id '{id}' is already bound to '{cell.ActorType.FullName}', not '{actorType.FullName}'.");
        }

        return true;
    }

    private static bool IsCompatibleActorType(Type existingActorType, Type requestedActorType)
    {
        return requestedActorType.IsAssignableFrom(existingActorType);
    }

    private static bool IsExactActorType(Type existingActorType, Type requestedActorType)
    {
        return existingActorType == requestedActorType;
    }

    private ActorCallContext? GetCurrentCallContext()
    {
        return _currentCallContext.Value;
    }

    private void SetCurrentCallContext(ActorCallContext? context)
    {
        _currentCallContext.Value = context;
    }

    private async Task RemoveCellWhenCompletedAsync(ActorId id, ActorCell cell)
    {
        try
        {
            await cell.Completion.ConfigureAwait(false);
        }
        catch
        {
            // A terminal mailbox fault must not reserve the public actor id forever.
        }
        finally
        {
            cell.MarkInvalid();
            _actors.TryRemove(new KeyValuePair<ActorId, ActorCell>(id, cell));
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
    }

    private readonly record struct ActorDiagnosticsCellSnapshot(
        string ActorType,
        ActorMailboxMetrics Metrics);

    private sealed class ActorCell
    {
        private readonly ActorId _id;
        private readonly IServiceProvider _services;
        private readonly ActorActivationCatalog _runtime;
        private readonly ActorRuntimeOptions _runtimeOptions;
        private readonly ActorMailbox _mailbox;
        private readonly ActorTimerOwner _timerOwner;
        private TaskCompletionSource? _timerAdmission;
        private ActorDirectoryRecord? _directoryRecord;
        private ActorActivationId _activationId;
        private int _activationState = (int)ActorActivationState.Creating;
        private bool _activated;
        // The mailbox owns stop completion. The operation lock protects the
        // later retirement acknowledgement, including exact-release retries.
        private bool _stopCompleted;
        private bool _retired;

        public ActorCell(
            ActorId id,
            ActorDirectoryRecord? directoryRecord,
            IActor actor,
            Type actorType,
            IServiceProvider services,
            ActorActivationCatalog runtime,
            ActorRuntimeOptions runtimeOptions,
            ActorRuntimeDiagnosticsPublisher diagnostics,
            Func<ActorCallContext?> getCurrentCallContext,
            Action<ActorCallContext?> setCurrentCallContext)
        {
            _id = id;
            _directoryRecord = directoryRecord;
            _activationId = directoryRecord?.ActivationId ?? ActorActivationId.New();
            Actor = actor;
            ActorType = actorType;
            _services = services;
            _runtime = runtime;
            _runtimeOptions = runtimeOptions;
            _mailbox = new ActorMailbox(
                id,
                actorType,
                runtimeOptions.MailboxCapacity,
                runtimeOptions.SlowMessageThreshold,
                DispatchAsync,
                getCurrentCallContext,
                setCurrentCallContext,
                diagnostics,
                runtime._draining.Token);
            _timerOwner = new ActorTimerOwner(DispatchTimerAsync,
                () => CurrentTurn.Value is { IsActive: true } turn && ReferenceEquals(turn.Cell, this));
        }

        public IActor Actor { get; }

        public ActorActivationId ActivationId => _activationId;

        public ActorDirectoryRecord? DirectoryRecord => Volatile.Read(ref _directoryRecord);

        public void SetDirectoryRecord(ActorDirectoryRecord record)
        {
            if (GetActivationState() != ActorActivationState.Creating)
                throw new InvalidOperationException("An Actor Directory claim can only be attached while creating.");
            _activationId = record.ActivationId;
            Volatile.Write(ref _directoryRecord, record);
        }

        public void ClearDirectoryRecord(ActorActivationId expectedActivation)
        {
            while (Volatile.Read(ref _directoryRecord) is { } current
                   && current.ActivationId == expectedActivation)
            {
                if (ReferenceEquals(
                        Interlocked.CompareExchange(ref _directoryRecord, null, current),
                        current))
                {
                    return;
                }
            }
        }

        public Type ActorType { get; }

        public Task Completion => _mailbox.Completion;

        public async ValueTask EnsureActivatedAsync(CancellationToken cancellationToken)
        {
            if (_activated)
            {
                return;
            }

            SetActivationState(ActorActivationState.Activating);
            await InvokeLifecycleAsync(
                static (actor, state, _) =>
                {
                    var cell = (ActorCell)state;
                    cell.ActivateCore(actor);
                    return new ValueTask<object?>((object?)null);
                },
                this,
                cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask<object?> InvokeAsync(
            Func<IActor, object, CancellationToken, ValueTask<object?>> callback,
            object state,
            CancellationToken cancellationToken,
            ActorWorkAdmission? admission = null,
            ActorAdmissionDeadline deadline = default)
        {
            // The catalog rejects a missing target before entering the cell.
            // A rejection escaping this turn belongs to a downstream call.
            try
            {
                if (CurrentTurn.Value is { IsActive: true } turn &&
                    ReferenceEquals(turn.Cell, this))
                {
                    deadline.ThrowIfExpired(cancellationToken);
                    var child = turn.EnterChild();
                    admission?.Accept();
                    CurrentTurn.Value = child;
                    try
                    {
                        return await callback(Actor, state, CancellationToken.None).ConfigureAwait(false);
                    }
                    finally
                    {
                        CurrentTurn.Value = turn;
                        try { await child.DisposeAsync().ConfigureAwait(false); }
                        finally { admission?.Complete(); }
                    }
                }

                ActorWorkItem work = new(callback, state, CancellationToken.None, admission);
                return await _mailbox.CallAsync(
                    work,
                    _runtimeOptions.CallTimeout,
                    _runtimeOptions.CallTimeout,
                    cancellationToken, deadline: deadline).ConfigureAwait(false);
            }
            catch (ActorNotFoundException error) when (error.DefinitelyNotExecuted)
            {
                throw error.ForEnclosingCall();
            }
        }

        public async ValueTask<object?> InvokeLifecycleAsync(
            Func<IActor, object, CancellationToken, ValueTask<object?>> callback,
            object state,
            CancellationToken cancellationToken)
        {
            ActorWorkItem work = new(callback, state, cancellationToken);
            return await _mailbox.CallAsync(
                work,
                _runtimeOptions.CallTimeout,
                _runtimeOptions.CallTimeout,
                cancellationToken,
                allowStopping: true).ConfigureAwait(false);
        }

        private ValueTask DispatchTimerAsync(ActorWorkItem work) =>
            GetActivationState() == ActorActivationState.Valid
                ? _mailbox.InvokeTimerAsync(work)
                : WaitForTimerAdmissionAsync(work);

        private async ValueTask WaitForTimerAdmissionAsync(ActorWorkItem work)
        {
            // Register before checking again so a concurrent state transition
            // cannot be lost. A due tick never occupies a slot needed by startup
            // or compensation. This signal belongs to this exact cell only.
            var signal = LazyInitializer.EnsureInitialized(ref _timerAdmission,
                static () => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            if (GetActivationState() is ActorActivationState.Creating or ActorActivationState.Activating)
                await signal.Task.WaitAsync(work.CancellationToken).ConfigureAwait(false);

            work.CancellationToken.ThrowIfCancellationRequested();
            if (GetActivationState() == ActorActivationState.Valid)
                await _mailbox.InvokeTimerAsync(work).ConfigureAwait(false);
        }

        public void OpenAdmission()
        {
            _mailbox.OpenAdmission();
            SetActivationState(ActorActivationState.Valid);
            if (GetActivationState() != ActorActivationState.Valid)
                _mailbox.BeginStopping();
        }

        public void BeginStopping()
        {
            _timerOwner.Stop();
            SetActivationState(ActorActivationState.Deactivating);
            _mailbox.BeginStopping();
        }

        public async ValueTask<bool> TryDrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (!_activated)
            {
                return true;
            }

            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            ActorWorkItem work = new(
                static (_, _, _) => new ValueTask<object?>((object?)null),
                string.Empty,
                linkedCts.Token);

            try
            {
                await _mailbox.CallAsync(
                    work,
                    timeout,
                    timeout,
                    linkedCts.Token,
                    allowStopping: true).ConfigureAwait(false);
                _activated = false;
                return true;
            }
            catch (TimeoutException)
            {
                await linkedCts.CancelAsync().ConfigureAwait(false);
                return false;
            }
            catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
            {
                return false;
            }
        }

        public ActorTellResult TryInvoke(
            Func<IActor, object, CancellationToken, ValueTask<object?>> callback,
            object state,
            CancellationToken cancellationToken,
            ActorWorkAdmission? admission = null,
            ActorAdmissionDeadline deadline = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ActorWorkItem work = new(callback, state, CancellationToken.None, admission);
            return _mailbox.TryPost(work, cancellationToken, deadline);
        }

        public async ValueTask StopAsync()
        {
            BeginStopping();
            try
            {
                await TryDrainAsync(_runtimeOptions.DeactivationTimeout).ConfigureAwait(false);
            }
            catch
            {
                throw;
            }

            await _mailbox.RequestStopAsync().ConfigureAwait(false);
        }

        public async ValueTask<ActorMailboxStopResult> StopAsync(TimeSpan drainTimeout)
        {
            BeginStopping();
            try
            {
                await TryDrainAsync(drainTimeout).ConfigureAwait(false);
            }
            catch
            {
                throw;
            }

            return await _mailbox.StopAsync(drainTimeout).ConfigureAwait(false);
        }

        public async ValueTask<bool> RetireAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            // Rejection must not cancel timers or close the target's admission.
            _mailbox.ThrowIfCircularCall();
            BeginStopping();
            if (_retired) return true;
            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            try
            {
                ActorWorkItem work = new(
                    static (actor, state, ct) => ((ActorCell)state).StopOnceAsync(actor, ct),
                    this,
                    linkedCts.Token);
                await _mailbox.CallAsync(
                    work,
                    timeout,
                    timeout,
                    linkedCts.Token,
                    allowStopping: true).ConfigureAwait(false);
                _activated = false;
                _retired = true;
                return true;
            }
            catch (TimeoutException)
            {
                // ActorMailbox owns an independent response-timeout timer. Under
                // scheduler pressure it can win the race with timeoutCts. Cancel
                // the queued lifecycle work explicitly before returning, or it
                // can run after the caller has observed a timed-out retirement.
                await linkedCts.CancelAsync().ConfigureAwait(false);
                return false;
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        // Every retry still passes the mailbox barrier. A late completion is
        // visible to the next turn even if the first caller stopped waiting.
        private async ValueTask<object?> StopOnceAsync(IActor actor, CancellationToken cancellationToken)
        {
            if (_stopCompleted || !_mailbox.HasOpenedAdmission) return null;
            var dispatcher = _runtime._lifecycleDispatcher;
            if (dispatcher.HasStopHook(ActorType))
            {
                try
                {
                    await dispatcher.StopAsync(ActorType, _id, actor, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The hook acknowledged cancellation. Cleanup can try again.
                    throw;
                }
                catch (Exception exception)
                {
                    _stopCompleted = true;
                    LogStopFailure(exception);
                    return null;
                }
            }

            _stopCompleted = true;
            return null;
        }

        public ActorMailboxMetrics GetMailboxMetrics()
        {
            return _mailbox.GetMetrics();
        }

        public bool TryGetMailboxMetrics(out ActorMailboxMetrics metrics)
        {
            if (GetActivationState() != ActorActivationState.Valid)
            {
                metrics = default;
                return false;
            }

            metrics = _mailbox.GetMetrics();
            return true;
        }

        public bool TryGetState(out ActorState state)
        {
            state = GetState();
            return true;
        }

        public ActorState GetState()
        {
            return GetActivationState() switch
            {
                ActorActivationState.Valid when _mailbox.IsStopping => ActorState.Draining,
                ActorActivationState.Valid => ActorState.Active,
                ActorActivationState.Creating or ActorActivationState.Activating or ActorActivationState.Deactivating => ActorState.Draining,
                _ => ActorState.Dead
            };
        }

        public ActorActivationState GetActivationState() =>
            (ActorActivationState)Volatile.Read(ref _activationState);

        public void MarkInvalid()
        {
            _timerOwner.Stop();
            SetActivationState(ActorActivationState.Invalid);
        }

        private void SetActivationState(ActorActivationState state)
        {
            var proposed = (int)state;
            while (true)
            {
                var current = Volatile.Read(ref _activationState);
                if (proposed <= current) return;
                if (Interlocked.CompareExchange(ref _activationState, proposed, current) != current)
                    continue;
                if (state is ActorActivationState.Valid or ActorActivationState.Deactivating or ActorActivationState.Invalid)
                    Interlocked.Exchange(ref _timerAdmission, null)?.TrySetResult();
                return;
            }
        }

        public void RequestStop()
        {
            _timerOwner.Stop();
            _ = _mailbox.RequestStopAsync();
        }

        private async ValueTask<object?> DispatchAsync(ActorWorkItem work)
        {
            using var publications = Lakona.Rpc.Server.RpcResponsePublicationScope.Attach(work.Publications);
            if (work.CancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(work.CancellationToken);
            }

            var previousTurn = CurrentTurn.Value;
            var currentTurn = new ActorTurnScope(this);
            object? result;
            try
            {
                CurrentTurn.Value = currentTurn;
                ActivateCore(Actor);
                result = await work.Callback(Actor, work.State, work.CancellationToken).ConfigureAwait(false);
            }
            finally
            {
                CurrentTurn.Value = previousTurn;
                await currentTurn.DisposeAsync().ConfigureAwait(false);
            }

            if (currentTurn.DeactivationRequested)
            {
                BeginStopping();
                ThreadPool.UnsafeQueueUserWorkItem(
                    static state => _ = ((ActorCell)state!).DeactivateSelfAsync(),
                    this);
            }
            return result;
        }

        private void ActivateCore(IActor actor)
        {
            if (_activated)
            {
                return;
            }

            if (actor is Actor typedActor)
            {
                typedActor.Attach(
                    new ActorContext(
                        _id,
                        _services,
                        _runtime,
                        () =>
                        {
                            if (CurrentTurn.Value is not { IsActive: true } turn
                                || !ReferenceEquals(turn.Cell, this))
                            {
                                throw new InvalidOperationException(
                                    "Actor deactivation can only be requested from the actor's active turn.");
                            }

                            turn.RequestDeactivation();
                        }, _timerOwner, activationId: _activationId));
            }

            _activated = true;
        }

        private async Task DeactivateSelfAsync()
        {
            try
            {
                var sink = _services.GetRequiredService<IActorSelfDeactivationSink>();
                await sink.DeactivateAsync(ActorType, _id, Actor).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _runtime.KeepLocalAdmissionClosed(ActorType, _id, Actor);
                // Explicit destruction remains available to retry. A failed
                // background attempt must not terminate the mailbox processor.
                _services.GetService<ILogger<ActorActivationCatalog>>()?.LogError(
                    exception,
                    "An Actor failed to complete its requested deactivation and remains draining until explicit destruction is retried.");
            }
        }

        private void LogStopFailure(Exception exception)
        {
            _services.GetService<ILogger<ActorActivationCatalog>>()?.LogWarning(
                exception,
                "Actor {ActorId} stop logic failed; cleanup will continue for the exact activation.",
                _id.Value);
        }
    }
}
