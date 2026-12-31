using System.Buffers;
using Lakona.Game.Cluster;
using Lakona.Game.Server.Hotfix;
using Lakona.Game.Server.Hotfix.Dispatch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Globalization;
using Lakona.Game.Server.Hosting;
using Lakona.Rpc.Core;

namespace Lakona.Game.Server.Actors;

internal sealed class HotfixActorClusterHandler
{
    private readonly IActorActivationDispatcher _runtime;
    private readonly LocalActorNodeIdentity _localNode;
    private readonly IClusterMembership _membership;
    private readonly IServiceProvider _services;
    private readonly ILogger<HotfixActorClusterHandler>? _logger;
    private readonly TimeProvider _timeProvider;

    public HotfixActorClusterHandler(
        IActorActivationDispatcher runtime,
        LocalActorNodeIdentity localNode,
        IClusterMembership membership,
        IServiceProvider services,
        ILogger<HotfixActorClusterHandler>? logger = null,
        TimeProvider? timeProvider = null)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _localNode = localNode ?? throw new ArgumentNullException(nameof(localNode));
        _membership = membership ?? throw new ArgumentNullException(nameof(membership));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal async ValueTask<TransportFrame> HandleActorRpcAsync(
        ReadOnlyMemory<byte> payload,
        bool tell,
        CancellationToken cancellationToken)
    {
        using var writer = new PooledFrameBufferWriter();
        await HandleActorRpcAsync(payload, tell, writer, cancellationToken)
            .ConfigureAwait(false);
        return writer.DetachFrame();
    }

    internal async ValueTask HandleActorRpcAsync(
        ReadOnlyMemory<byte> payload,
        bool tell,
        IBufferWriter<byte> response,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);
        ClusterActorWireRequest wireRequest;
        try
        {
            wireRequest = ClusterActorWireCodec.DecodeRequest(payload);
        }
        catch
        {
            ClusterActorWireCodec.WriteReply(
                response,
                RemoteActorStatus.DeserializationFailed,
                "Remote Actor request header could not be decoded.",
                RemoteActorRetrySafety.DefinitelyNotExecuted);
            return;
        }

        var admissionGate = _services.GetService<IDistributedWorkAdmissionGate>();
        DistributedWorkAdmission admission = default;
        if (admissionGate is not null && !admissionGate.TryEnter(out admission))
        {
            ClusterActorWireCodec.WriteReply(
                response,
                RemoteActorStatus.Backpressure,
                "Distributed work admission is closed.",
                RemoteActorRetrySafety.DefinitelyNotExecuted);
            return;
        }

        var workAdmission = new ActorWorkAdmission(admissionGate, admission);
        try
        {
            await HandleActorRpcCoreAsync(wireRequest, tell, response, cancellationToken, workAdmission)
                .ConfigureAwait(false);
        }
        finally
        {
            workAdmission.CompleteIfRejected();
        }
    }

    private async ValueTask HandleActorRpcCoreAsync(
        ClusterActorWireRequest wireRequest,
        bool tell,
        IBufferWriter<byte> response,
        CancellationToken cancellationToken,
        ActorWorkAdmission admission)
    {
        var header = wireRequest.Header;
        ClusterInvocationLifetime lifetime;
        try
        {
            lifetime = ClusterInvocationLifetime.FromTimeToLive(
                TimeSpan.FromTicks(header.TimeToLiveTicks),
                _timeProvider,
                cancellationToken,
                _logger);
        }
        catch (Exception error)
        {
            ClusterInvocationLifetime.LogSchedulingFailure(_logger, error);
            ClusterActorWireCodec.WriteReply(
                response,
                RemoteActorStatus.ExecutionFailed,
                ClusterInvocationLifetime.SchedulingFailureMessage,
                RemoteActorRetrySafety.DefinitelyNotExecuted);
            return;
        }

        await using (lifetime.ConfigureAwait(false))
        {
            try
            {
                await HandleActorRpcWithinLifetimeAsync(
                        wireRequest, tell, response, lifetime, admission)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!admission.WasAccepted
                && !cancellationToken.IsCancellationRequested && lifetime.SchedulingFailed)
            {
                ClusterActorWireCodec.WriteReply(response, RemoteActorStatus.ExecutionFailed,
                    ClusterInvocationLifetime.SchedulingFailureMessage, RemoteActorRetrySafety.DefinitelyNotExecuted);
            }
            catch (OperationCanceledException) when (tell && !admission.WasAccepted
                && !cancellationToken.IsCancellationRequested && lifetime.IsExpired)
            {
                ClusterActorWireCodec.WriteReply(
                    response,
                    RemoteActorStatus.Expired,
                    "Remote Actor tell expired before mailbox acceptance.",
                    RemoteActorRetrySafety.DefinitelyNotExecuted);
            }
        }
    }

    private async ValueTask HandleActorRpcWithinLifetimeAsync(
        ClusterActorWireRequest wireRequest,
        bool tell,
        IBufferWriter<byte> response,
        ClusterInvocationLifetime lifetime,
        ActorWorkAdmission admission)
    {
        var cancellationToken = lifetime.Token;
        var header = wireRequest.Header;

        var actorId = ActorId.From(header.ActorId);
        var proofFailure = await ValidateRpcTargetAndActivationAsync(
                actorId,
                wireRequest.TargetProof,
                cancellationToken)
            .ConfigureAwait(false);
        if (proofFailure != ActorRequestProofFailureReason.None)
        {
            ClusterDiagnostics.RecordActorRequestProofFailure(proofFailure);
            ClusterActorWireCodec.WriteReply(
                response,
                RemoteActorStatus.RouteNotFound,
                "Remote Actor target or activation is stale.",
                RemoteActorRetrySafety.DefinitelyNotExecuted);
            return;
        }

        var accessor = _services.GetService<IHotfixRuntimeAccessor>();
        if (accessor is null)
        {
            ClusterActorWireCodec.WriteReply(
                response,
                RemoteActorStatus.RouteNotFound,
                "The Hotfix runtime is unavailable.",
                RemoteActorRetrySafety.DefinitelyNotExecuted);
            return;
        }

        HotfixRuntimeSnapshotLease lease;
        try
        {
            lease = accessor.AcquireCurrent();
        }
        catch (ObjectDisposedException)
        {
            ClusterActorWireCodec.WriteReply(
                response,
                RemoteActorStatus.RouteNotFound,
                "The Hotfix runtime has stopped.",
                RemoteActorRetrySafety.DefinitelyNotExecuted);
            return;
        }

        var table = lease.Snapshot.DispatchTable;
        if (table is null || !table.TryResolveActorMethod(header.MethodId, out var descriptor))
        {
            lease.Dispose();
            ClusterActorWireCodec.WriteReply(
                response,
                RemoteActorStatus.RouteNotFound,
                $"Remote Actor method '{header.MethodId}' is not loaded.",
                RemoteActorRetrySafety.DefinitelyNotExecuted);
            return;
        }

        object? request;
        try
        {
            request = descriptor.Codec.DeserializeRequest(wireRequest.Body);
        }
        catch
        {
            lease.Dispose();
            ClusterActorWireCodec.WriteReply(
                response,
                RemoteActorStatus.DeserializationFailed,
                "Remote Actor request payload could not be decoded.",
                RemoteActorRetrySafety.DefinitelyNotExecuted);
            return;
        }

        if (tell)
        {
            if (descriptor.ResultType is not null)
            {
                lease.Dispose();
                ClusterActorWireCodec.WriteReply(
                    response,
                    RemoteActorStatus.HandlerUnavailable,
                    "A result-returning Actor method cannot be sent as a tell.",
                    RemoteActorRetrySafety.DefinitelyNotExecuted);
                return;
            }

            ActorTellResult accepted;
            try
            {
                lifetime.Deadline.ThrowIfExpired(cancellationToken);
                accepted = _runtime.TryTellExact(
                    descriptor.ActorType,
                    actorId,
                    wireRequest.TargetProof.ActivationId,
                    CreateTellCallback(accessor, header.MethodId, request, admission),
                    cancellationToken, admission.Accept, lifetime.Deadline);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || lifetime.IsExpired)
            {
                throw;
            }
            catch
            {
                ClusterActorWireCodec.WriteReply(response, RemoteActorStatus.ExecutionFailed);
                return;
            }
            finally
            {
                lease.Dispose();
            }

            ClusterActorWireCodec.WriteReply(response, MapTellStatus(accepted));
            return;
        }

        try
        {
            object? result;
            try
            {
                lifetime.Deadline.ThrowIfExpired(cancellationToken);
                result = await _runtime.AskExactAsync(
                        descriptor.ActorType,
                        actorId,
                        wireRequest.TargetProof.ActivationId,
                        async (actor, ct) =>
                        {
                            try
                            {
                                // Acquire inside the turn: the caller can stop waiting
                                // while accepted work is still queued or running.
                                using var executionLease = accessor.AcquireCurrent();
                                using var dispatchScope = executionLease.EnterDispatchScope();
                                return await executionLease.Snapshot.DispatchTable!.InvokeActorAsync(
                                        header.MethodId,
                                        actor,
                                        request,
                                        descriptor.ResultType,
                                        ct)
                                    .ConfigureAwait(false);
                            }
                            finally { admission.Complete(); }
                        },
                        cancellationToken,
                        admission.Accept, lifetime.Deadline)
                    .ConfigureAwait(false);
            }
            catch (ActorCallException exception)
            {
                ClusterActorWireCodec.WriteReply(
                    response,
                    MapRemoteStatus(exception),
                    exception.Message,
                    !admission.WasAccepted && exception is ActorNotFoundException { DefinitelyNotExecuted: true }
                        ? RemoteActorRetrySafety.DefinitelyNotExecuted
                        : RemoteActorRetrySafety.Indeterminate);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested
                || (!admission.WasAccepted && lifetime.IsExpired))
            {
                throw;
            }
            catch (Exception exception)
            {
                ClusterActorWireCodec.WriteReply(
                    response,
                    RemoteActorStatus.ExecutionFailed,
                    exception.Message);
                return;
            }

            ClusterActorWireCodec.WriteReply(
                response,
                RemoteActorStatus.Replied,
                writeBody: writer => descriptor.Codec.SerializeResult(writer, result));
        }
        finally
        {
            lease.Dispose();
        }
    }

    private async ValueTask<ActorRequestProofFailureReason> ValidateRpcTargetAndActivationAsync(
        ActorId actorId,
        ClusterActorTargetProof proof,
        CancellationToken cancellationToken)
    {
        var snapshot = _membership.Current;
        if (proof.Target.Cluster != snapshot.Cluster)
        {
            return ActorRequestProofFailureReason.ClusterIncarnation;
        }

        while (snapshot.View.CompareTo(proof.MembershipView) < 0)
        {
            snapshot = await _membership.WaitForChangeAsync(
                    snapshot.View,
                    cancellationToken)
                .ConfigureAwait(false);

            if (proof.Target.Cluster != snapshot.Cluster)
            {
                return ActorRequestProofFailureReason.ClusterIncarnation;
            }
        }

        var localMember = snapshot.Members.SingleOrDefault(member =>
            member.Reference.Node == _localNode.NodeId
            && member.State == ClusterMemberState.Active);
        if (localMember is null)
        {
            return ActorRequestProofFailureReason.LocalNode;
        }

        if (proof.Target.Node != localMember.Reference.Node)
        {
            return ActorRequestProofFailureReason.TargetNode;
        }

        if (proof.Target.Incarnation != localMember.Reference.Incarnation)
        {
            return ActorRequestProofFailureReason.NodeIncarnation;
        }

        var cache = _services.GetService<IActorDirectoryCache>();
        ActorDirectoryRecord? record = null;
        if (cache is null || !cache.TryGetRecord(actorId, out record) || record is null)
        {
            var directory = _services.GetService<IActorDirectory>();
            if (directory is null)
            {
                return ActorRequestProofFailureReason.DirectoryUnavailable;
            }

            record = await directory.ResolveAsync(actorId, cancellationToken).ConfigureAwait(false);
            if (record is not null)
            {
                cache?.Set(record);
            }
        }

        return record?.OwnerReference == localMember.Reference
            && record.ActivationId == proof.ActivationId
                ? ActorRequestProofFailureReason.None
                : ActorRequestProofFailureReason.Activation;
    }

    private static RemoteActorStatus MapTellStatus(ActorTellResult result)
    {
        return result switch
        {
            ActorTellResult.Accepted => RemoteActorStatus.Accepted,
            ActorTellResult.ActorNotFound => RemoteActorStatus.RouteNotFound,
            ActorTellResult.MailboxFull => RemoteActorStatus.Backpressure,
            ActorTellResult.ActorUnavailable => RemoteActorStatus.HandlerUnavailable,
            _ => RemoteActorStatus.ExecutionFailed
        };
    }

    private static RemoteActorStatus MapRemoteStatus(ActorCallException exception)
    {
        return exception.Status switch
        {
            ActorCallStatus.ActorNotFound => RemoteActorStatus.RouteNotFound,
            ActorCallStatus.Backpressure => RemoteActorStatus.Backpressure,
            ActorCallStatus.Timeout => RemoteActorStatus.Timeout,
            ActorCallStatus.NodeUnavailable => RemoteActorStatus.NodeUnavailable,
            ActorCallStatus.Expired => RemoteActorStatus.Expired,
            _ => RemoteActorStatus.ExecutionFailed
        };
    }

    private static Func<IActor, CancellationToken, ValueTask> CreateTellCallback(
        IHotfixRuntimeAccessor accessor,
        ulong methodId,
        object? request,
        ActorWorkAdmission admission)
    {
        // Keep the queued closure separate from admission-time descriptors and leases.
        // Only the executing turn owns a generation, just as for local posts and calls.
        return async (actor, ct) =>
        {
            try
            {
                using var lease = accessor.AcquireCurrent();
                using var dispatchScope = lease.EnterDispatchScope();
                await lease.Snapshot.DispatchTable!.InvokeActorAsync(
                    methodId, actor, request, typeof(void), ct).ConfigureAwait(false);
            }
            finally { admission.Complete(); }
        };
    }
}
