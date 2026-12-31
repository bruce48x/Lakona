namespace Lakona.Game.Server.HotfixAdmin;

public sealed partial class HotfixAdminController
{
    // Writers serialize whole operations. Status readers only share the brief
    // pointer-file section, never validation, publication or retirement.
    private readonly SemaphoreSlim _pointerLock = new(1, 1);
    private readonly Lock _statusLock = new();
    private long _sequence;
    private HotfixAdminOperation? _activeOperation;
    private HotfixAdminDiagnostic? _lastOperationFailure;
    private IReadOnlyList<string> _lastOperationWarnings = [];

    public async Task<HotfixStatusResponse> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await _pointerLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await _store.ReadPointerAsync("current.txt", cancellationToken).ConfigureAwait(false);
            var previous = await _store.ReadPointerAsync("previous.txt", cancellationToken).ConfigureAwait(false);
            lock (_statusLock)
            {
                var snapshot = _manager.Current;
                return new HotfixStatusResponse(
                    _options.DebugWatcher, current, previous, snapshot.Version, snapshot.DispatchTableVersion,
                    snapshot.Methods.Count, snapshot.LastReloadStatus?.ToString(), snapshot.LastFailureMessage,
                    _options.BuildTag)
                {
                    ActiveOperation = _activeOperation,
                    LastOperationFailure = _lastOperationFailure,
                    LastOperationWarnings = _lastOperationWarnings
                };
            }
        }
        finally { _pointerLock.Release(); }
    }

    private async Task<HotfixStatusResponse> RunOperationAsync(
        string kind,
        string? version,
        Func<Task<IReadOnlyList<string>?>> execute,
        CancellationToken cancellationToken)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_statusLock)
                _activeOperation = new(++_sequence, kind, "request", version);
            try
            {
                var warnings = await execute().ConfigureAwait(false);
                lock (_statusLock)
                {
                    // An idempotent retry confirms the prior publication and its warnings.
                    if (warnings is not null) _lastOperationWarnings = warnings;
                    _lastOperationFailure = null;
                    _activeOperation = null;
                }
            }
            catch
            {
                lock (_statusLock) _activeOperation = null;
                throw;
            }

            return await GetStatusAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _operationLock.Release(); }
    }

    private void SetPhase(string phase, string? target = null)
    {
        lock (_statusLock)
            _activeOperation = _activeOperation! with
            {
                Phase = phase,
                TargetVersion = target ?? _activeOperation!.TargetVersion
            };
    }

    private void RecordFailure(HotfixAdminDiagnostic failure)
    {
        lock (_statusLock)
        {
            _lastOperationFailure = failure;
            _lastOperationWarnings = [];
        }
    }

    private async Task SwitchPointersAsync(string version, string? oldCurrent, string? oldPrevious, CancellationToken token)
    {
        await _pointerLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _store.WritePointerAsync("previous.txt", oldCurrent, token).ConfigureAwait(false);
            try
            {
                await _store.WritePointerAsync("current.txt", version, token).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                // Each replacement is atomic. If the second failed, only the
                // first file needs compensation before readers can resume.
                try { await _store.WritePointerAsync("previous.txt", oldPrevious, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception restore) { throw new AggregateException(failure, restore); }
                throw;
            }
        }
        finally { _pointerLock.Release(); }
    }

    private async Task RestorePointersAsync(string? current, string? previous, Exception original)
    {
        SetPhase("restore");
        await _pointerLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            List<Exception>? errors = null;
            try { await _store.WritePointerAsync("current.txt", current, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error) { (errors ??= [original]).Add(error); }
            try { await _store.WritePointerAsync("previous.txt", previous, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error) { (errors ??= [original]).Add(error); }
            if (errors is not null) throw new AggregateException(errors);
        }
        finally { _pointerLock.Release(); }
    }
}
