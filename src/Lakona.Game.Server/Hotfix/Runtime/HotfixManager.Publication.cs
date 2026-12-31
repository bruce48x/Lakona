using Lakona.Game.Server.Hosting;
using Lakona.Game.Server.Hotfix.Abstractions;
using Lakona.Game.Server.Hotfix.Dispatch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Lakona.Game.Server.Hotfix;

public sealed partial class HotfixManager
{
    private async ValueTask ValidatePublicationCandidateAsync(
        HotfixRuntimeSnapshot candidate,
        CancellationToken cancellationToken)
    {
        _components.Validate(candidate);
        _rootServices?.GetService<Sessions.GameSessionLifecycleBindings>()?.Validate(candidate.DispatchTable?.SessionLifecycleIdentities ?? []);
        var previous = Volatile.Read(ref _publication).Runtime;
        foreach (var participant in _publicationParticipants)
        {
            await participant.ValidateAsync(
                previous,
                candidate,
                cancellationToken).ConfigureAwait(false);
        }
    }

    internal async ValueTask<HotfixReloadResult> PublishCandidateAsync(
        HotfixRuntimeSnapshot runtimeSnapshot,
        HotfixSnapshot snapshot,
        CancellationToken cancellationToken,
        string? requestedVersion = null,
        string? requestedPath = null,
        IReadOnlyList<string>? dependencyWarnings = null)
    {
        ArgumentNullException.ThrowIfNull(runtimeSnapshot);
        ArgumentNullException.ThrowIfNull(snapshot);
        var rollbackTimeout = TimeSpan.Zero;
        HotfixDispatchRuntimeScope.Binding? binding = null;
        var previousPublication = Volatile.Read(ref _publication);
        var transactions = new List<IHotfixRuntimePublicationTransaction>(_publicationParticipants.Count);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            rollbackTimeout = LakonaNodeLifecycle.ValidateShutdownTimeout(
                _rootServices?.GetService<IOptions<HostOptions>>()?.Value.ShutdownTimeout ?? TimeSpan.FromSeconds(30));
            await ValidatePublicationCandidateAsync(runtimeSnapshot, cancellationToken).ConfigureAwait(false);
            binding = new HotfixDispatchRuntimeScope.Binding(runtimeSnapshot);
            foreach (var participant in _publicationParticipants)
            {
                transactions.Add(await participant.PrepareAsync(
                    previousPublication.Runtime,
                    runtimeSnapshot,
                    cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("A publication participant returned a null transaction."));
            }

            using (binding.Value.AcquireLease())
            {
                await _components.StartAsync(runtimeSnapshot, _rootServices, cancellationToken).ConfigureAwait(false);
                foreach (var transaction in transactions)
                {
                    await transaction.ActivateAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var nextPublication = new HotfixPublicationState(
                snapshot,
                runtimeSnapshot,
                runtimeSnapshot.DispatchTable ?? previousPublication.DispatchTable);
            void Publish()
            {
                HotfixDispatch.ReplaceProvider(_dispatchTableProvider);
                Volatile.Write(ref _publication, nextPublication);
            }
            if (_rootServices?.GetService<Sessions.GameSessionLifecycleBindings>() is { } sessionBindings)
                sessionBindings.Publish(runtimeSnapshot.DispatchTable?.SessionLifecycleIdentities ?? [], Publish);
            else
                Publish();
            _components.Commit();
        }
        catch (Exception original) when (!ReferenceEquals(runtimeSnapshot, Volatile.Read(ref _publication).Runtime))
        {
            var cleanup = await AbortPublicationAsync(runtimeSnapshot, binding, transactions,
                rollbackTimeout, original is OperationCanceledException).ConfigureAwait(false);
            if (original is OperationCanceledException)
            {
                if (cleanup.Count != 0)
                    throw new AggregateException("Hotfix publication cancellation cleanup failed.",
                        [original, .. cleanup.Select(static item => item.Exception)]);
                throw;
            }

            var failure = cleanup.Count == 0 ? original :
                new AggregateException("Hotfix publication and cleanup failed.",
                    [original, .. cleanup.Select(static item => item.Exception)]);
            return RejectCandidate(
                failure,
                requestedVersion ?? snapshot.Version,
                requestedPath ?? snapshot.SourcePath,
                [HotfixDiagnostics.Message(original), .. cleanup.Select(static item => item.Diagnostic)],
                recordAttempt: true);
        }

        var cleanupFailures = new List<PublicationCleanupFailure>();
        cleanupFailures.AddRange(await CommitPublicationTransactionsAsync(transactions).ConfigureAwait(false));
        cleanupFailures.AddRange(await DisposePublicationTransactionsAsync(
            transactions,
            "published").ConfigureAwait(false));

        _retirementTasks.RemoveAll(static task => task.IsCompletedSuccessfully);
        if (!ReferenceEquals(previousPublication.Runtime, HotfixPublicationState.Empty.Runtime))
        {
            previousPublication.Runtime.Retire();
            if (previousPublication.Runtime.RetirementCompletion.IsCompletedSuccessfully)
            {
                var failures = await ObserveAndLogRetirementAsync(
                        previousPublication.Runtime,
                        "retired",
                        previousPublication.Snapshot.Version,
                        previousPublication.Snapshot.SourcePath)
                    .ConfigureAwait(false);
                cleanupFailures.AddRange(failures.Select(static failure =>
                    new PublicationCleanupFailure("published", "retirement", "previous runtime", failure)));
            }
            else
            {
                // Existing calls may still hold leases. Do not delay publication for their retirement.
                _retirementTasks.Add(ObserveAndLogRetirementAsync(
                    previousPublication.Runtime,
                    "retired",
                    previousPublication.Snapshot.Version,
                    previousPublication.Snapshot.SourcePath));
            }
        }

        var status = cleanupFailures.Count == 0 && (dependencyWarnings?.Count ?? 0) == 0
            ? HotfixReloadStatus.Succeeded
            : HotfixReloadStatus.SucceededWithWarnings;
        var currentSnapshot = status == HotfixReloadStatus.Succeeded
            ? snapshot
            : snapshot.WithReloadStatus(status);
        if (status == HotfixReloadStatus.SucceededWithWarnings)
        {
            var publication = Volatile.Read(ref _publication);
            Volatile.Write(ref _publication, publication.WithSnapshot(currentSnapshot));
        }

        return new HotfixReloadResult(
            status,
            currentSnapshot,
            requestedVersion ?? snapshot.Version,
            requestedPath ?? snapshot.SourcePath,
            [.. (dependencyWarnings ?? []), .. cleanupFailures.Select(static failure => failure.Diagnostic)]);
    }

    private async ValueTask<List<PublicationCleanupFailure>> AbortPublicationAsync(
        HotfixRuntimeSnapshot runtime,
        HotfixDispatchRuntimeScope.Binding? binding,
        IReadOnlyList<IHotfixRuntimePublicationTransaction> transactions,
        TimeSpan timeout,
        bool canceled)
    {
        var failures = new List<PublicationCleanupFailure>();
        var phase = canceled ? "cancellation" : "rollback";
        if (binding is { } prepared)
        {
            // Business compensation requires this candidate's services. It must
            // never fall through to another generation when entering the scope fails.
            try
            {
                using var lease = prepared.AcquireLease();
                for (var index = transactions.Count - 1; index >= 0; index--)
                {
                    var transaction = transactions[index];
                    try { await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception error)
                    {
                        failures.Add(new(phase, "rollback", transaction.GetType().FullName ?? transaction.GetType().Name, error));
                        _diagnostics.Rollback(error);
                    }
                }

                try
                {
                    using var rollback = new CancellationTokenSource(timeout);
                    foreach (var error in await _components.RollbackAsync(runtime, rollback.Token).ConfigureAwait(false))
                        failures.Add(new(phase, "rollback", "components", error));
                }
                catch (Exception error) { failures.Add(new(phase, "rollback", "components", error)); }
            }
            catch (Exception error) { failures.Add(new(phase, "rollback", "candidate scope", error)); }
        }

        // Transaction disposal releases stable host resources such as Startup
        // Actor admission. Neither disposal nor retirement depends on the scope.
        try
        {
            failures.AddRange(await DisposePublicationTransactionsAsync(transactions, phase).ConfigureAwait(false));
        }
        catch (Exception error) { failures.Add(new(phase, "disposal", "transactions", error)); }
        try
        {
            foreach (var error in await RetireCandidateAsync(runtime).ConfigureAwait(false))
                failures.Add(new(phase, "retirement", "candidate", error));
        }
        catch (Exception error) { failures.Add(new(phase, "retirement", "candidate", error)); }
        return failures;
    }

    private async ValueTask<IReadOnlyList<PublicationCleanupFailure>> DisposePublicationTransactionsAsync(
        IReadOnlyList<IHotfixRuntimePublicationTransaction> transactions,
        string phase)
    {
        var failures = new List<PublicationCleanupFailure>();
        for (var index = transactions.Count - 1; index >= 0; index--)
        {
            var transaction = transactions[index];
            try
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                var failure = new PublicationCleanupFailure(
                    phase,
                    "disposal",
                    transaction.GetType().FullName ?? transaction.GetType().Name,
                    exception);
                failures.Add(failure);
                _diagnostics.Disposal(exception, failure.TransactionType, phase);
            }
        }

        return failures;
    }

    private async ValueTask<IReadOnlyList<PublicationCleanupFailure>> CommitPublicationTransactionsAsync(
        IReadOnlyList<IHotfixRuntimePublicationTransaction> transactions)
    {
        var failures = new List<PublicationCleanupFailure>();
        foreach (var transaction in transactions)
        {
            try
            {
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                var failure = new PublicationCleanupFailure(
                    "published",
                    "commit",
                    transaction.GetType().FullName ?? transaction.GetType().Name,
                    exception);
                failures.Add(failure);
                _diagnostics.Commit(exception, failure.TransactionType);
            }
        }

        return failures;
    }

    private sealed record PublicationCleanupFailure(
        string Phase,
        string Operation,
        string TransactionType,
        Exception Exception)
    {
        public string Diagnostic => Operation == "rollback" || (Operation == "retirement" && Phase != "published")
            ? HotfixDiagnostics.Message(Exception)
            : $"Hotfix publication transaction {TransactionType} {Operation} failed during {Phase} cleanup: {HotfixDiagnostics.Message(Exception)}";
    }
}
