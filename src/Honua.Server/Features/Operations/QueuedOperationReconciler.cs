// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Infrastructure;

namespace Honua.Server.Features.Operations;

// Backend callbacks never own operation-instance transitions.
internal sealed partial class QueuedOperationReconciler(
    IOperationInstanceStore instanceStore,
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    ILogger<QueuedOperationReconciler> logger) : BackgroundService
{
    private const int DefaultMaxItemsPerSweep = 50;
    internal static readonly TimeSpan AbandonedAcceptedAge = TimeSpan.FromHours(1);
    internal static readonly TimeSpan AuditRetryWindow = TimeSpan.FromDays(1);
    internal const string AbandonedAcceptedReason =
        "The server stopped tracking this accepted operation before it finished, so its outcome is unknown. Check the affected resources before retrying.";
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan DefaultSweepTimeBudget = TimeSpan.FromSeconds(30);
    private const string LeaseId = "operation-instance-queued-reconciler";
    private readonly string _ownerId = $"{Environment.MachineName}:{Guid.NewGuid():N}";

    internal int MaxItemsPerSweep { get; init; } = DefaultMaxItemsPerSweep;

    internal TimeSpan SweepTimeBudget { get; init; } = DefaultSweepTimeBudget;

    // Returns true when this process is still actively executing the accepted call.
    internal Func<string, bool>? IsOperationRunning { get; init; }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => PeriodicBackgroundLoop.RunAsync(
            new PeriodicBackgroundLoopOptions
            {
                Interval = SweepInterval,
                TimeProvider = clock,
                ExecuteIterationAsync = SweepOnceAsync,
                OnIterationError = ex => Log.SweepFailed(logger, ex)
            },
            stoppingToken);

    internal async Task SweepOnceAsync(CancellationToken cancellationToken = default)
    {
        if (!await instanceStore.TryAcquireLeaseAsync(LeaseId, _ownerId, LeaseDuration, cancellationToken)
                .ConfigureAwait(false))
        {
            return;
        }

        using var sweepBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        sweepBudget.CancelAfter(SweepTimeBudget);

        try
        {
            await ReconcileActiveEnvelopesAsync(sweepBudget).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (sweepBudget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            Log.SweepBudgetExhausted(logger);
        }
        finally
        {
            await ReconcilerLeaseHelper.ReleaseLeaseBestEffortAsync(
                LeaseId,
                ct => instanceStore.ReleaseLeaseAsync(LeaseId, _ownerId, ct),
                logger).ConfigureAwait(false);
        }
    }

    private async Task ReconcileActiveEnvelopesAsync(CancellationTokenSource sweepBudget)
    {
        var now = clock.GetUtcNow();
        var candidates = (await instanceStore.ListActiveAsync(sweepBudget.Token).ConfigureAwait(false))
            .Where(envelope => ShouldReconcile(envelope, now))
            .Take(MaxItemsPerSweep)
            .ToArray();
        foreach (var envelope in candidates)
        {
            sweepBudget.Token.ThrowIfCancellationRequested();
            try
            {
                await ReconcileAsync(envelope, sweepBudget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (sweepBudget.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.ItemReconcileFailed(logger, envelope.OperationInstanceId, envelope.OperationId, ex);
            }
        }
    }

    private bool ShouldReconcile(OperationHandle envelope, DateTimeOffset now)
        => envelope.PendingReconciliationAudit is not null
            || envelope.Status is OperationHandleStatus.Queued or OperationHandleStatus.Running
            || IsAbandonedAccepted(envelope, now);

    private bool IsAbandonedAccepted(OperationHandle envelope, DateTimeOffset now)
        => envelope.Status == OperationHandleStatus.Accepted
            && envelope.UpdatedAt <= now - AbandonedAcceptedAge
            && IsOperationRunning?.Invoke(envelope.OperationInstanceId) != true;

    private async Task ReconcileAsync(OperationHandle envelope, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog>();
        if (envelope.PendingReconciliationAudit is not null)
        {
            await TryFlushPendingAuditAsync(envelope, auditLog, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (IsAbandonedAccepted(envelope, clock.GetUtcNow()))
        {
            await SettleAbandonedAcceptedAsync(envelope, auditLog, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ReconcileFromExecutorAsync(envelope, scope.ServiceProvider, cancellationToken).ConfigureAwait(false);
    }

    private async Task SettleAbandonedAcceptedAsync(
        OperationHandle envelope,
        IAuditLog auditLog,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var pendingAudit = CreatePendingAudit(envelope, OperationHandleStatus.Indeterminate, now);
        var updated = envelope with
        {
            Status = OperationHandleStatus.Indeterminate,
            Reason = AbandonedAcceptedReason,
            UpdatedAt = now,
            PendingReconciliationAudit = pendingAudit,
        };
        await CommitThenAuditAsync(new PendingTransition(envelope, updated), auditLog, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task ReconcileFromExecutorAsync(
        OperationHandle envelope,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(envelope.TenantId))
        {
            // The persisted envelope owns this background scope. Job status reads enforce
            // tenant equality, so restore its accepted tenant before resolving the executor.
            services.GetRequiredService<RequestTenantContext>()
                .Set(envelope.TenantId, TenantContextSource.Default);
        }

        var executor = services.GetServices<IOperationExecutor>()
            .SingleOrDefault(candidate => string.Equals(candidate.OperationId, envelope.OperationId, StringComparison.Ordinal));
        if (executor is null)
        {
            Log.ExecutorMissing(logger, envelope.OperationInstanceId, envelope.OperationId);
            return;
        }

        var observed = await executor.GetStatusAsync(envelope, cancellationToken).ConfigureAwait(false);
        if (observed.Status == envelope.Status)
        {
            return;
        }

        var now = clock.GetUtcNow();
        var updated = envelope with
        {
            Status = observed.Status,
            UpdatedAt = now,
            Result = observed.Result,
            Reason = observed.Reason,
            ResourceIds = observed.ResourceIds,
            MetadataRevision = observed.MetadataRevision,
            EvidenceRefs = observed.EvidenceRefs,
            PendingReconciliationAudit = CreatePendingAudit(envelope, observed.Status, now),
        };
        await CommitThenAuditAsync(
            new PendingTransition(envelope, updated),
            services.GetRequiredService<IAuditLog>(),
            cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct PendingTransition(OperationHandle Previous, OperationHandle Updated);

    private async Task CommitThenAuditAsync(
        PendingTransition transition,
        IAuditLog auditLog,
        CancellationToken cancellationToken)
    {
        if (!await instanceStore.TrySetAsync(transition.Updated, transition.Previous.Version, cancellationToken).ConfigureAwait(false))
        {
            Log.VersionConflict(logger, transition.Previous.OperationInstanceId, transition.Previous.Version);
            return;
        }

        var committed = transition.Updated with { Version = transition.Previous.Version + 1 };
        await TryFlushPendingAuditAsync(committed, auditLog, cancellationToken).ConfigureAwait(false);
    }

    private async Task TryFlushPendingAuditAsync(
        OperationHandle envelope,
        IAuditLog auditLog,
        CancellationToken cancellationToken)
    {
        var pending = envelope.PendingReconciliationAudit;
        if (pending is null)
        {
            return;
        }

        if (clock.GetUtcNow() > pending.RetryUntil)
        {
            Log.AuditRetryExpired(logger, envelope.OperationInstanceId, pending.Action);
            await instanceStore.TrySetAsync(envelope with { PendingReconciliationAudit = null }, envelope.Version, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var auditId = await TryRecordPendingAuditAsync(pending, auditLog, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(auditId))
        {
            Log.AuditMissing(logger, envelope.OperationInstanceId);
            return;
        }

        var audited = envelope with
        {
            AuditId = auditId,
            PendingReconciliationAudit = null,
            EvidenceRefs = [.. envelope.EvidenceRefs, $"backend-transition-audit:{auditId}"],
        };
        if (!await instanceStore.TrySetAsync(audited, envelope.Version, cancellationToken).ConfigureAwait(false))
        {
            Log.VersionConflict(logger, envelope.OperationInstanceId, envelope.Version);
        }
    }

    private static async Task<string?> TryRecordPendingAuditAsync(
        PendingOperationAudit pending,
        IAuditLog auditLog,
        CancellationToken cancellationToken)
    {
        try
        {
            return await auditLog.RecordAsync(new AuditEvent
            {
                Timestamp = pending.OccurredAt,
                EventType = AuditEventType.AdminAction,
                Actor = pending.Actor,
                ActorType = AuditActorType.System,
                ResourceType = pending.ResourceType,
                ResourceId = pending.ResourceId,
                Action = pending.Action,
                Outcome = pending.Outcome,
                CorrelationId = pending.CorrelationId,
                Details = pending.Details,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static PendingOperationAudit CreatePendingAudit(
        OperationHandle envelope,
        OperationHandleStatus newStatus,
        DateTimeOffset now)
        => new()
        {
            Actor = "operation-instance-reconciler",
            ResourceType = "operation_instance",
            ResourceId = envelope.OperationInstanceId,
            Action = AuditAction(newStatus),
            Outcome = newStatus is OperationHandleStatus.Completed or OperationHandleStatus.Running
                ? AuditOutcome.Success
                : AuditOutcome.Failure,
            CorrelationId = envelope.CorrelationId,
            Details = $"operationId={envelope.OperationId};jobId={envelope.JobId};status={newStatus}",
            OccurredAt = now,
            RetryUntil = now + AuditRetryWindow,
        };

    private static string AuditAction(OperationHandleStatus status) => status switch
    {
        OperationHandleStatus.Completed => "operation.completed",
        OperationHandleStatus.Running => "operation.running",
        OperationHandleStatus.Cancelled => "operation.cancelled",
        OperationHandleStatus.Indeterminate => "operation.indeterminate",
        _ => "operation.failed",
    };

    private static partial class Log
    {
        [LoggerMessage(7425, LogLevel.Warning, "Queued operation reconciler sweep failed")]
        public static partial void SweepFailed(ILogger logger, Exception exception);

        [LoggerMessage(7426, LogLevel.Error, "No actuator can reconcile operation instance '{OperationInstanceId}' ({OperationId})")]
        public static partial void ExecutorMissing(ILogger logger, string operationInstanceId, string operationId);

        [LoggerMessage(7427, LogLevel.Error, "Reconciliation audit identity was unavailable for operation instance '{OperationInstanceId}'")]
        public static partial void AuditMissing(ILogger logger, string operationInstanceId);

        [LoggerMessage(7428, LogLevel.Warning, "Refused stale reconciliation write for operation instance '{OperationInstanceId}' at version {ExpectedVersion}")]
        public static partial void VersionConflict(ILogger logger, string operationInstanceId, long expectedVersion);

        [LoggerMessage(7429, LogLevel.Warning, "Queued operation reconciliation failed for operation instance '{OperationInstanceId}' ({OperationId}); continuing sweep")]
        public static partial void ItemReconcileFailed(ILogger logger, string operationInstanceId, string operationId, Exception exception);

        [LoggerMessage(7430, LogLevel.Warning, "Queued operation reconciler sweep reached its time budget before lease expiry; remaining items deferred to next sweep")]
        public static partial void SweepBudgetExhausted(ILogger logger);

        [LoggerMessage(7434, LogLevel.Error, "Gave up retrying reconciliation audit '{Action}' for operation instance '{OperationInstanceId}' after one day")]
        public static partial void AuditRetryExpired(ILogger logger, string operationInstanceId, string action);
    }
}
