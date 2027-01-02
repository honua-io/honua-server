// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Features.Operations.Services;

public sealed class OperationEnvelopeFactory(
    IOperationInstanceStore instanceStore,
    IAuditLog auditLog,
    TimeProvider clock,
    ILogger? logger = null) : IOperationEnvelopeFactory
{
    public static readonly TimeSpan AbandonedAcceptedAge = TimeSpan.FromHours(1);
    internal static readonly TimeSpan IndeterminateAuditRetryWindow = TimeSpan.FromDays(1);
    internal const string AbandonedAcceptedReason =
        "The server stopped tracking this accepted operation before it finished, so its outcome is unknown. Check the affected resources before retrying.";
    private const string RequestHashEvidencePrefix = "idempotency-request-sha256:";

    private readonly OperationFaultLog _faultLog = new(logger ?? NullLogger.Instance);

    internal static string RequestBinding(string requestHash) => RequestHashEvidencePrefix + requestHash;

    internal static IReadOnlyList<string> PreserveRequestBinding(OperationHandle envelope, IReadOnlyList<string> evidenceRefs)
    {
        var binding = envelope.EvidenceRefs.FirstOrDefault(reference => reference.StartsWith(RequestHashEvidencePrefix, StringComparison.Ordinal));
        return binding is null || evidenceRefs.Contains(binding, StringComparer.Ordinal)
            ? evidenceRefs
            : [binding, .. evidenceRefs];
    }

    public async Task<OperationHandle> CreateAcceptedAsync(
        string operationId,
        OperationPolicyContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentNullException.ThrowIfNull(context);

        var now = clock.GetUtcNow();
        var operationInstanceId = string.IsNullOrWhiteSpace(context.OperationInstanceId)
            ? string.IsNullOrWhiteSpace(context.IdempotencyKey)
                ? $"opinst-{Guid.NewGuid():N}"
                : DeriveIdempotentInstanceId(operationId, context.IdempotencyKey, context.TenantId)
            : context.OperationInstanceId;
        // Normalize before durable acceptance so a malformed handoff id never becomes a record.
        var rootProvisioningOperationId = RootProvisioningOperationIds.Normalize(context.RootProvisioningOperationId);
        var acceptanceAttempt = $"acceptance-attempt:{Guid.NewGuid():N}";
        var envelope = new OperationHandle
        {
            OperationInstanceId = operationInstanceId,
            OperationId = operationId,
            TenantId = context.TenantId,
            SubmittedBy = context.PrincipalId,
            CorrelationId = string.IsNullOrWhiteSpace(context.CorrelationId)
                ? $"corr-{Guid.NewGuid():N}"
                : context.CorrelationId,
            Status = OperationHandleStatus.Accepted,
            CreatedAt = now,
            UpdatedAt = now,
            AuthorizationOutcome = context.AuthorizationOutcome,
            RootProvisioningOperationId = rootProvisioningOperationId,
            EvidenceRefs = context.IdempotencyRequestHash is { } requestHash
                ? [RequestBinding(requestHash), acceptanceAttempt]
                : [acceptanceAttempt],
        };

        var ownsAcceptance = false;
        try
        {
            try
            {
                ownsAcceptance = await instanceStore.TryCreateAsync(envelope, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A lost store reply does not prove that creation failed. Only the
                // nonce from this attempt can authorize cleanup of an unaudited v0.
                await FailUncertainAcceptanceAsync(envelope, acceptanceAttempt).ConfigureAwait(false);
                throw;
            }
            envelope = envelope with
            {
                EvidenceRefs = envelope.EvidenceRefs.Where(reference => reference != acceptanceAttempt).ToArray(),
            };
            if (!ownsAcceptance)
            {
                if (!string.IsNullOrWhiteSpace(context.IdempotencyKey))
                {
                    return await TouchIdempotentRetryAsync(envelope, context, cancellationToken).ConfigureAwait(false);
                }

                return Failure(envelope, "The canonical operation instance could not be durably accepted.");
            }

            var auditId = await auditLog.RecordAsync(new AuditEvent
            {
                Timestamp = clock.GetUtcNow(),
                EventType = AuditEventType.AdminAction,
                Actor = context.PrincipalId ?? AuditEvent.AnonymousActor,
                ActorType = OperationAuditActor.ResolveType(context),
                ActorAgent = OperationAuditActor.ResolveAgent(context),
                ResourceType = "operation_instance",
                ResourceId = envelope.OperationInstanceId,
                Action = "operation.accepted",
                Outcome = AuditOutcome.Success,
                CorrelationId = envelope.CorrelationId,
                Details = $"operationId={envelope.OperationId};status={envelope.Status}",
            }, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(auditId))
            {
                return await PersistFailureAsync(
                        envelope,
                        "The operation was not accepted because durable audit persistence did not return an identity.")
                    .ConfigureAwait(false);
            }

            envelope = envelope with { AuditId = auditId, UpdatedAt = clock.GetUtcNow() };
            await instanceStore.SetAsync(envelope, cancellationToken).ConfigureAwait(false);
            return envelope;
        }
        catch (OperationCanceledException)
        {
            if (ownsAcceptance)
            {
                await PersistFailureAsync(envelope, "Operation acceptance was canceled.").ConfigureAwait(false);
            }
            throw;
        }
        catch (CapabilityUnavailableException)
        {
            // Preserve the structured dependency receipt for REST/MCP while
            // retaining a failed envelope if acceptance reached durable storage.
            if (ownsAcceptance)
            {
                await PersistFailureAsync(envelope, "Operation acceptance requires an unavailable capability.")
                    .ConfigureAwait(false);
            }
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _faultLog.Record(envelope, "acceptance", ex);
            if (!ownsAcceptance)
            {
                return Failure(envelope, $"The idempotent invocation could not be read or audited ({ex.GetType().Name}).");
            }
            return await PersistFailureAsync(
                    envelope,
                    $"The canonical operation instance could not be durably accepted ({ex.GetType().Name}).")
                .ConfigureAwait(false);
        }
    }

    public async Task<OperationHandle> CompleteCacheHitAsync(
        string operationId,
        OperationPolicyContext context,
        string sourceOperationInstanceId,
        string? sourceAuditId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceOperationInstanceId);
        var accepted = await CreateAcceptedAsync(operationId, context, cancellationToken).ConfigureAwait(false);
        if (accepted.Status == OperationHandleStatus.Failed)
        {
            return accepted;
        }

        var auditId = await auditLog.RecordAsync(new AuditEvent
        {
            Timestamp = clock.GetUtcNow(),
            EventType = AuditEventType.AdminAction,
            Actor = context.PrincipalId ?? AuditEvent.AnonymousActor,
            ActorType = OperationAuditActor.ResolveType(context),
            ActorAgent = OperationAuditActor.ResolveAgent(context),
            ResourceType = "operation_instance",
            ResourceId = accepted.OperationInstanceId,
            Action = "operation.cache-hit",
            Outcome = AuditOutcome.Success,
            CorrelationId = accepted.CorrelationId,
            Details = $"operationId={operationId};sourceOperationInstanceId={sourceOperationInstanceId}",
        }, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(auditId))
        {
            return await PersistFailureAsync(
                    accepted,
                    "The cached result was not returned because durable audit persistence did not return an identity.")
                .ConfigureAwait(false);
        }

        var evidence = new List<string>
        {
            $"accepted-audit:{accepted.AuditId}",
            $"cached-operation-instance:{sourceOperationInstanceId}",
        };
        if (!string.IsNullOrWhiteSpace(sourceAuditId))
        {
            evidence.Add($"cached-audit:{sourceAuditId}");
        }

        var completed = accepted with
        {
            Status = OperationHandleStatus.Completed,
            AuditId = auditId,
            UpdatedAt = clock.GetUtcNow(),
            EvidenceRefs = evidence,
        };
        await instanceStore.SetAsync(completed, cancellationToken).ConfigureAwait(false);
        return completed;
    }

    private async Task FailUncertainAcceptanceAsync(OperationHandle attempted, string acceptanceAttempt)
    {
        try
        {
            var current = await instanceStore.GetAsync(attempted.OperationInstanceId, CancellationToken.None).ConfigureAwait(false);
            if (current is not { Version: 0, Status: OperationHandleStatus.Accepted } ||
                !string.IsNullOrWhiteSpace(current.AuditId) ||
                !current.EvidenceRefs.Contains(acceptanceAttempt, StringComparer.Ordinal))
            {
                return;
            }

            // A concurrent transition after the read must win over this cleanup.
            await instanceStore.TrySetAsync(
                    Failure(current, "Operation acceptance could not be confirmed after durable creation."),
                    current.Version,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _faultLog.Record(attempted, "acceptance cleanup", ex);
            // Preserve the original dependency/cancellation failure. Never grant
            // actuation when the durable result cannot be established.
        }
    }

    private async Task<OperationHandle> PersistFailureAsync(OperationHandle envelope, string reason)
    {
        var failed = Failure(envelope, reason);
        try
        {
            await instanceStore.SetAsync(failed, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _faultLog.Record(failed, "failure persistence", ex);
            return failed with
            {
                Reason = $"{reason} The failure envelope could not be durably persisted ({ex.GetType().Name}).",
            };
        }

        return failed;
    }

    private async Task<OperationHandle> TouchIdempotentRetryAsync(
        OperationHandle attempted,
        OperationPolicyContext context,
        CancellationToken cancellationToken)
    {
        var existing = await instanceStore.GetAsync(attempted.OperationInstanceId, cancellationToken).ConfigureAwait(false);
        if (context.IdempotencyRequestHash is not null && existing is not null)
        {
            return await TouchBoundRetryAsync(existing, context, cancellationToken).ConfigureAwait(false);
        }

        if (existing is null || !string.Equals(existing.TenantId, context.TenantId, StringComparison.Ordinal))
        {
            return Failure(attempted, "The idempotent invocation exists but has not completed durable acceptance.");
        }

        if (ProvisioningRootConflict(existing, context) is { } rootConflict)
        {
            return rootConflict;
        }

        if (await TryResolveInFlightOrIndeterminateAsync(existing, context, cancellationToken).ConfigureAwait(false) is { } settled)
        {
            return settled;
        }

        if (string.IsNullOrWhiteSpace(existing.AuditId))
        {
            return Failure(attempted, "The idempotent invocation exists but has not completed durable acceptance.");
        }

        var retryAuditId = await RecordUnboundRetryAuditAsync(existing, context, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(retryAuditId))
        {
            return Failure(existing, "The idempotent retry touch could not be durably audited.");
        }

        return await PersistUnboundRetryTouchAsync(existing, retryAuditId, cancellationToken).ConfigureAwait(false);
    }

    private Task<string?> RecordUnboundRetryAuditAsync(
        OperationHandle existing,
        OperationPolicyContext context,
        CancellationToken cancellationToken)
        => auditLog.RecordAsync(new AuditEvent
        {
            Timestamp = clock.GetUtcNow(),
            EventType = AuditEventType.AdminAction,
            Actor = context.PrincipalId ?? AuditEvent.AnonymousActor,
            ActorType = OperationAuditActor.ResolveType(context),
            ActorAgent = OperationAuditActor.ResolveAgent(context),
            ResourceType = "operation_instance",
            ResourceId = existing.OperationInstanceId,
            Action = "operation.retry",
            Outcome = AuditOutcome.Success,
            CorrelationId = existing.CorrelationId,
            Details = $"operationId={existing.OperationId};idempotencyKey={context.IdempotencyKey}",
        }, cancellationToken);

    private async Task<OperationHandle> PersistUnboundRetryTouchAsync(
        OperationHandle existing,
        string retryAuditId,
        CancellationToken cancellationToken)
    {
        var canResetCancellation = existing.Status == OperationHandleStatus.Cancelled ||
            (existing.Status == OperationHandleStatus.Failed &&
             string.Equals(existing.Reason, "Operation acceptance was canceled.", StringComparison.Ordinal));
        var touched = existing with
        {
            Status = canResetCancellation ? OperationHandleStatus.Accepted : existing.Status,
            UpdatedAt = clock.GetUtcNow(),
            Reason = canResetCancellation ? null : existing.Reason,
            EvidenceRefs = [.. existing.EvidenceRefs, $"retry-audit:{retryAuditId}"],
        };
        if (await instanceStore.TrySetAsync(touched, existing.Version, cancellationToken).ConfigureAwait(false))
        {
            return touched;
        }

        var current = await instanceStore.GetAsync(existing.OperationInstanceId, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return Failure(existing, "The idempotent invocation is no longer durably readable.") with { Result = null };
        }

        return current.Status == OperationHandleStatus.Accepted
            ? Conflict(current, "The idempotent invocation is still being accepted or executed; retry later.")
            : current with { EvidenceRefs = [.. current.EvidenceRefs, $"retry-audit:{retryAuditId}"] };
    }

    private async Task<OperationHandle> TouchBoundRetryAsync(
        OperationHandle existing,
        OperationPolicyContext context,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(existing.TenantId, context.TenantId, StringComparison.Ordinal) ||
            !existing.EvidenceRefs.Contains(RequestBinding(context.IdempotencyRequestHash!), StringComparer.Ordinal))
        {
            return Conflict(existing, "The idempotency key is already bound to a different request.");
        }

        if (ProvisioningRootConflict(existing, context) is { } rootConflict)
        {
            return rootConflict;
        }

        if (existing.Status == OperationHandleStatus.Failed && string.IsNullOrWhiteSpace(existing.AuditId))
        {
            return Failure(existing, "The original operation failed durable acceptance; use a new idempotency key after resolving the dependency failure.") with { Result = null };
        }

        if (await TryResolveInFlightOrIndeterminateAsync(existing, context, cancellationToken).ConfigureAwait(false) is { } settled)
        {
            return settled;
        }

        if (string.IsNullOrWhiteSpace(existing.AuditId))
        {
            return Conflict(existing, "The idempotent invocation is still being accepted or executed; retry later.");
        }

        var retryAuditId = await auditLog.RecordAsync(new AuditEvent
        {
            Timestamp = clock.GetUtcNow(),
            EventType = AuditEventType.AdminAction,
            Actor = context.PrincipalId ?? AuditEvent.AnonymousActor,
            ActorType = OperationAuditActor.ResolveType(context),
            ActorAgent = OperationAuditActor.ResolveAgent(context),
            ResourceType = "operation_instance",
            ResourceId = existing.OperationInstanceId,
            Action = "operation.retry",
            Outcome = AuditOutcome.Success,
            CorrelationId = existing.CorrelationId,
            Details = $"operationId={existing.OperationId}",
        }, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(retryAuditId))
        {
            return Failure(existing, "The idempotent retry could not be durably audited.") with { Result = null };
        }

        // A queued job can progress while the retry is audited. Reading the latest
        // projection avoids a stale retry overwriting a worker's terminal transition.
        var current = await instanceStore.GetAsync(existing.OperationInstanceId, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return Failure(existing, "The idempotent invocation is no longer durably readable.") with { Result = null };
        }
        // Approved replay can claim a waiting envelope while the retry is audited.
        // A retry must never receive Accepted, which grants dispatcher actuation.
        return current.Status == OperationHandleStatus.Accepted
            ? Conflict(current, "The idempotent invocation is still being accepted or executed; retry later.")
            : current with { EvidenceRefs = [.. current.EvidenceRefs, $"retry-audit:{retryAuditId}"] };
    }

    private async Task<OperationHandle?> TryResolveInFlightOrIndeterminateAsync(
        OperationHandle existing,
        OperationPolicyContext context,
        CancellationToken cancellationToken)
    {
        if (IsAbandonedAccepted(existing))
        {
            return await SettleAbandonedAcceptedAsync(existing, context, cancellationToken).ConfigureAwait(false);
        }

        if (existing.Status == OperationHandleStatus.Indeterminate && string.IsNullOrWhiteSpace(existing.AuditId))
        {
            return existing;
        }

        if (existing.Status == OperationHandleStatus.Accepted)
        {
            // The atomic TryCreate winner owns actuation. Never return Accepted to a
            // concurrent retry, and never write its projection over the owner's progress.
            return Conflict(existing, "The idempotent invocation is still being accepted or executed; retry later.");
        }

        return null;
    }

    private bool IsAbandonedAccepted(OperationHandle existing)
        => existing.Status == OperationHandleStatus.Accepted
            && existing.UpdatedAt <= clock.GetUtcNow() - AbandonedAcceptedAge;

    private async Task<OperationHandle> SettleAbandonedAcceptedAsync(
        OperationHandle existing,
        OperationPolicyContext context,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var settled = existing with
        {
            Status = OperationHandleStatus.Indeterminate,
            Reason = AbandonedAcceptedReason,
            UpdatedAt = now,
            PendingReconciliationAudit = BuildAbandonedAcceptedAudit(existing, context, now),
        };
        if (!await instanceStore.TrySetAsync(settled, existing.Version, cancellationToken).ConfigureAwait(false))
        {
            return await ReadCurrentAfterSettlementConflictAsync(existing, cancellationToken).ConfigureAwait(false);
        }

        var committed = settled with { Version = existing.Version + 1 };
        return await TryAuditAbandonedSettlementAsync(committed, context, cancellationToken).ConfigureAwait(false);
    }

    private static PendingOperationAudit BuildAbandonedAcceptedAudit(
        OperationHandle existing,
        OperationPolicyContext context,
        DateTimeOffset now)
    {
        return new PendingOperationAudit
        {
            Actor = context.PrincipalId ?? AuditEvent.AnonymousActor,
            ResourceType = "operation_instance",
            ResourceId = existing.OperationInstanceId,
            Action = "operation.indeterminate",
            Outcome = AuditOutcome.Failure,
            CorrelationId = existing.CorrelationId,
            Details = $"operationId={existing.OperationId};previousStatus={existing.Status};status={OperationHandleStatus.Indeterminate}",
            OccurredAt = now,
            RetryUntil = now + IndeterminateAuditRetryWindow,
        };
    }

    private async Task<OperationHandle> ReadCurrentAfterSettlementConflictAsync(
        OperationHandle existing,
        CancellationToken cancellationToken)
    {
        var current = await instanceStore.GetAsync(existing.OperationInstanceId, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return Failure(existing, "The idempotent invocation is no longer durably readable.") with { Result = null };
        }

        return current.Status == OperationHandleStatus.Accepted
            ? Conflict(current, "The idempotent invocation is still being accepted or executed; retry later.")
            : current;
    }

    private async Task<OperationHandle> TryAuditAbandonedSettlementAsync(
        OperationHandle committed,
        OperationPolicyContext context,
        CancellationToken cancellationToken)
    {
        var pending = committed.PendingReconciliationAudit;
        if (pending is null)
        {
            return committed;
        }

        try
        {
            var auditId = await auditLog.RecordAsync(BuildPendingAuditEvent(pending, context), cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(auditId))
            {
                return committed;
            }

            var audited = committed with
            {
                AuditId = auditId,
                UpdatedAt = clock.GetUtcNow(),
                PendingReconciliationAudit = null,
            };
            return await instanceStore.TrySetAsync(audited, committed.Version, cancellationToken).ConfigureAwait(false)
                ? audited with { Version = committed.Version + 1 }
                : committed;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            _faultLog.Record(committed, "abandoned acceptance audit", ex);
            return committed;
        }
    }

    private static AuditEvent BuildPendingAuditEvent(PendingOperationAudit pending, OperationPolicyContext context)
    {
        return new AuditEvent
        {
            Timestamp = pending.OccurredAt,
            EventType = AuditEventType.AdminAction,
            Actor = pending.Actor,
            ActorType = OperationAuditActor.ResolveType(context),
            ActorAgent = OperationAuditActor.ResolveAgent(context),
            ResourceType = pending.ResourceType,
            ResourceId = pending.ResourceId,
            Action = pending.Action,
            Outcome = pending.Outcome,
            CorrelationId = pending.CorrelationId,
            Details = pending.Details,
        };
    }

    private OperationHandle? ProvisioningRootConflict(OperationHandle existing, OperationPolicyContext context)
    {
        try
        {
            RootProvisioningOperationIds.RejectRelabel(
                existing.RootProvisioningOperationId,
                context.RootProvisioningOperationId);
            return null;
        }
        catch (ResourceConflictException ex)
        {
            // Return the conflict projection without writing. The outer acceptance catch
            // would otherwise persist a failure over the recorded root.
            return Conflict(existing, ex.Message);
        }
    }

    private OperationHandle Conflict(OperationHandle existing, string reason) => Failure(existing, reason) with
    {
        Result = new OperationResultSummary
        {
            Summary = reason,
            Details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["statusCode"] = "409",
                ["errorKind"] = "conflict",
            },
        },
    };

    private static string DeriveIdempotentInstanceId(string operationId, string idempotencyKey, string? tenantId)
    {
        var key = $"{operationId}:{idempotencyKey}";
        var material = System.Text.Encoding.UTF8.GetBytes(tenantId is null ? key : $"{tenantId.Length}:{tenantId}:{key}");
        var hash = System.Security.Cryptography.SHA256.HashData(material);
        return $"opinst-{Convert.ToHexString(hash)[..32].ToLowerInvariant()}";
    }

    private OperationHandle Failure(OperationHandle envelope, string reason) => envelope with
    {
        Status = OperationHandleStatus.Failed,
        UpdatedAt = clock.GetUtcNow(),
        Reason = reason,
    };
}
