// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Exceptions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;

namespace Honua.ControlPlane;

internal sealed partial class CoordinatedReleaseControlService(
    IEnumerable<IWorkflowOperationStore> workflowStores,
    OperationHumanApprovalAuthority? approvalAuthority = null)
{
    private readonly IWorkflowOperationStore? _workflowStore = workflowStores.FirstOrDefault();

    public async Task<WorkflowOperationRecord> CreateAsync(
        CoordinatedReleaseContainerSpec container,
        MetadataReleaseExecutionPlan metadataPlan,
        string targetEnvironment,
        string? requestedBy,
        string? reason,
        string? idempotencyKey,
        string? correlationId,
        ClaimsPrincipal? requester = null,
        TenantContextOptions? tenantOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(metadataPlan);
        MetadataReleaseControlService.ValidatePlan(metadataPlan);
        MetadataReleaseControlService.ValidateAuditFields(reason, idempotencyKey, correlationId);
        EnsureDurableStoreConfigured();

        var now = DateTimeOffset.UtcNow;
        // Default the idempotency key to the package id so the operation id is deterministic and the
        // package-based read endpoint can recompute it without a separate store index.
        var effectiveIdempotencyKey = (string.IsNullOrWhiteSpace(idempotencyKey) ? metadataPlan.PackageId : idempotencyKey).Trim();
        var operationId = CreateOperationId(metadataPlan.PackageId, effectiveIdempotencyKey);
        var request = new ReleaseRequest(container, metadataPlan, targetEnvironment);

        var context = CoordinatedReleasePrincipal.Capture(
            new CoordinatedReleaseContext
            {
                PackageId = metadataPlan.PackageId,
                TargetEnvironment = targetEnvironment,
                Container = container,
                MetadataPlan = metadataPlan,
                CurrentStep = CoordinatedReleaseStep.Preflight,
                Steps = BuildInitialLedger(container, now)
            },
            requester,
            tenantOptions);

        var operation = new WorkflowOperationRecord
        {
            OperationId = operationId,
            Kind = WorkflowOperationKind.CoordinatedRelease,
            Status = WorkflowOperationStatus.Submitted,
            CreatedAt = now,
            UpdatedAt = now,
            CurrentPhase = "Submitted coordinated platform-upgrade release; awaiting preflight.",
            Audit = new OperationAuditInfo
            {
                RequestedBy = requestedBy,
                RequestedByActorId = CanonicalSecurityActor.Resolve(requester) is { IsDurablyRevalidatable: true } actor
                    ? actor.ActorId : null,
                TenantId = context.RequesterTenantId,
                Reason = reason,
                IdempotencyKey = effectiveIdempotencyKey,
                CorrelationId = correlationId,
                RequestFingerprint = CreateRequestFingerprint(request)
            },
            Concurrency = new OperationConcurrencyPolicy
            {
                PartitionKey = $"{targetEnvironment}:coordinated-release:{metadataPlan.ResourceSemanticId}",
                RequiresExclusiveLease = true
            },
            CoordinatedRelease = context
        };

        var legacy = await TryReuseLegacyAsync(
            effectiveIdempotencyKey, request, cancellationToken).ConfigureAwait(false);
        if (legacy is not null)
        {
            return legacy;
        }

        var created = await _workflowStore!.TryCreateAsync(operation, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!created)
        {
            var existing = await _workflowStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
            if (existing != null)
            {
                EnsureMatchingIdempotentRequest(existing, effectiveIdempotencyKey, request);
                return existing;
            }

            throw new InvalidOperationException("Failed to durably record the coordinated release operation.");
        }

        return operation;
    }

    private sealed record ReleaseRequest(
        CoordinatedReleaseContainerSpec Container,
        MetadataReleaseExecutionPlan Plan,
        string TargetEnvironment);

    private async Task<WorkflowOperationRecord?> TryReuseLegacyAsync(
        string effectiveIdempotencyKey,
        ReleaseRequest request,
        CancellationToken cancellationToken)
    {
        var legacyId = MetadataReleaseControlService.CreateLegacyOperationId("coordinated-release", effectiveIdempotencyKey);
        if (legacyId is null)
        {
            return null;
        }

        var legacy = await _workflowStore!.GetAsync(legacyId, cancellationToken).ConfigureAwait(false);
        if (legacy is null)
        {
            return null;
        }

        EnsureMatchingIdempotentRequest(legacy, effectiveIdempotencyKey, request);
        return legacy;
    }

    public async Task<WorkflowOperationRecord?> ApproveGateAsync(
        string operationId,
        CoordinatedReleaseStep gate,
        string? requestedBy,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        EnsureDurableStoreConfigured();

        var operation = await _workflowStore!.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
        if (operation is null || operation.Kind != WorkflowOperationKind.CoordinatedRelease || operation.CoordinatedRelease is null)
        {
            return null;
        }

        if (operation.Status != WorkflowOperationStatus.AwaitingApproval ||
            operation.CoordinatedRelease.CurrentStep != gate)
        {
            throw new InvalidOperationException("The coordinated release is not awaiting approval at the requested gate.");
        }

        var context = operation.CoordinatedRelease;
        var authority = approvalAuthority ?? throw new HumanApprovalRequiredException();
        var evidence = await authority.VerifyGateAsync(operation, gate,
            new OperationProposalApprovalContext { ApprovedBy = requestedBy ?? string.Empty, TenantId = operation.Audit.TenantId ?? string.Empty },
            cancellationToken).ConfigureAwait(false);
        var updatedContext = gate switch
        {
            CoordinatedReleaseStep.ContainerRollout => context with
            {
                ContainerGateApproved = true,
                ContainerHumanApproval = evidence,
                GateApprovedBy = evidence.ActorId,
            },
            CoordinatedReleaseStep.MetadataAndSchema => context with
            {
                DataGateApproved = true,
                DataHumanApproval = evidence,
                GateApprovedBy = evidence.ActorId,
            },
            _ => throw new InvalidOperationException($"Coordinated release step '{gate}' is not an approvable gate.")
        };

        var updated = operation with
        {
            Status = WorkflowOperationStatus.Reconciling,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = $"Operator approved the {gate} gate.",
            Audit = operation.Audit with
            {
                Reason = reason ?? operation.Audit.Reason
            },
            CoordinatedRelease = updatedContext
        };

        if (!await _workflowStore.TrySetAsync(updated, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The coordinated release changed while the gate was being approved.");
        }

        return updated with { Version = updated.Version + 1 };
    }

    public async Task<WorkflowOperationRecord?> RequestRollbackAsync(
        string operationId,
        string? requestedBy,
        string? reason,
        CancellationToken cancellationToken = default)
    {
        EnsureDurableStoreConfigured();

        var operation = await _workflowStore!.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
        if (operation is null || operation.Kind != WorkflowOperationKind.CoordinatedRelease || operation.CoordinatedRelease is null)
        {
            return null;
        }

        if (operation.Status is WorkflowOperationStatus.RolledBack or WorkflowOperationStatus.Failed
            or WorkflowOperationStatus.RollbackRequested)
        {
            return operation;
        }

        var updated = operation with
        {
            Status = WorkflowOperationStatus.RollbackRequested,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = "Operator requested coordinated rollback; unwinding completed steps in reverse order.",
            Audit = operation.Audit with
            {
                Reason = reason ?? operation.Audit.Reason
            },
            CoordinatedRelease = operation.CoordinatedRelease with
            {
                CurrentStep = CoordinatedReleaseStep.RollingBack,
                RollbackRequestedBy = string.IsNullOrWhiteSpace(requestedBy)
                    ? operation.CoordinatedRelease.RollbackRequestedBy
                    : requestedBy
            }
        };

        if (!await _workflowStore.TrySetAsync(updated, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The coordinated release changed while rollback was being requested.");
        }

        return updated;
    }

    public async Task<WorkflowOperationRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default)
    {
        EnsureDurableStoreConfigured();
        return await _workflowStore!.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkflowOperationRecord?> GetByPackageIdAsync(string packageId, CancellationToken cancellationToken = default)
    {
        EnsureDurableStoreConfigured();
        var operationId = CreateOperationId(packageId, packageId);
        var current = await _workflowStore!.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
        if (current is not null)
        {
            return current;
        }

        var legacyId = MetadataReleaseControlService.CreateLegacyOperationId("coordinated-release", packageId);
        if (legacyId is null)
        {
            return null;
        }

        var legacy = await _workflowStore.GetAsync(legacyId, cancellationToken).ConfigureAwait(false);
        return legacy is not null
            && legacy.Kind == WorkflowOperationKind.CoordinatedRelease
            && string.Equals(legacy.CoordinatedRelease?.PackageId.Trim(), packageId.Trim(), StringComparison.Ordinal)
                ? legacy
                : null;
    }

    private static IReadOnlyList<CoordinatedReleaseStepState> BuildInitialLedger(
        CoordinatedReleaseContainerSpec container,
        DateTimeOffset at)
    {
        return
        [
            Step(CoordinatedReleaseStep.Preflight, requiresApproval: false, reversible: false, at,
                "Validate the container, DB-script, and metadata artifacts."),
            Step(CoordinatedReleaseStep.Backup, requiresApproval: false, reversible: false, at,
                "Capture backups (no-op for the additive reversible path)."),
            Step(CoordinatedReleaseStep.ContainerRollout, requiresApproval: container.RequiresExplicitApproval, reversible: true, at,
                $"Roll out container image '{container.DesiredImage}'."),
            Step(CoordinatedReleaseStep.MetadataAndSchema, requiresApproval: true, reversible: true, at,
                "Apply the additive DB schema change and activate the new metadata revision."),
            Step(CoordinatedReleaseStep.Smoke, requiresApproval: false, reversible: false, at,
                "Smoke-verify the upgraded platform across all three artifacts."),
            Step(CoordinatedReleaseStep.Promote, requiresApproval: false, reversible: false, at,
                "Promote the coordinated release to the target environment.")
        ];
    }

    private static CoordinatedReleaseStepState Step(
        CoordinatedReleaseStep step,
        bool requiresApproval,
        bool reversible,
        DateTimeOffset at,
        string detail) => new()
        {
            Step = step,
            Status = CoordinatedReleaseStepStatus.Pending,
            RequiresApproval = requiresApproval,
            IsReversible = reversible,
            Detail = detail,
            At = at
        };

    private static void EnsureMatchingIdempotentRequest(
        WorkflowOperationRecord existing,
        string idempotencyKey,
        ReleaseRequest request)
    {
        if ((string.Equals(existing.Audit.RequestFingerprint, CreateRequestFingerprint(request), StringComparison.Ordinal) ||
             IsTheRequestOfAnEarlierBuild(existing, request)) &&
            string.Equals(existing.Audit.IdempotencyKey, idempotencyKey, StringComparison.Ordinal))
        {
            return;
        }

        throw new ResourceConflictException(
            $"Idempotency key '{existing.Audit.IdempotencyKey}' is already associated with a different coordinated-release request.");
    }

    // The earlier fingerprint left out part of the request, so the stored request has to match as well. The rollout
    // replaces the stored current image with the one it observed, which says nothing about the request.
    private static bool IsTheRequestOfAnEarlierBuild(WorkflowOperationRecord existing, ReleaseRequest request)
    {
        if (existing.CoordinatedRelease is not { } release ||
            !string.Equals(existing.Audit.RequestFingerprint, CreateEarlierRequestFingerprint(request), StringComparison.Ordinal))
        {
            return false;
        }

        var storedContainer = string.IsNullOrWhiteSpace(release.ContainerOperationId)
            ? release.Container
            : release.Container with { CurrentImage = request.Container.CurrentImage };
        var stored = new ReleaseRequest(storedContainer, release.MetadataPlan, release.TargetEnvironment);
        return string.Equals(CreateRequestFingerprint(stored), CreateRequestFingerprint(request), StringComparison.Ordinal);
    }

    private static string CreateEarlierRequestFingerprint(ReleaseRequest request)
        => HashFingerprint(new StringBuilder()
            .Append("environment=").Append(request.TargetEnvironment.Trim()).Append('\n')
            .Append("package=").Append(request.Plan.PackageId.Trim()).Append('\n')
            .Append("containerTarget=").Append(request.Container.TargetId.Trim()).Append('\n')
            .Append("containerImage=").Append(request.Container.DesiredImage.Trim()).Append('\n')
            .Append("resource=").Append(request.Plan.ResourceSemanticId.Trim()).Append('\n')
            .Append("field=").Append(request.Plan.NewFieldName.Trim()).Append('\n')
            .Append("scriptId=").Append(request.Plan.Script.ScriptId.Trim()).Append('\n'));

    private static string HashFingerprint(StringBuilder text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));

    private static string CreateRequestFingerprint(ReleaseRequest request)
    {
        var (container, plan, targetEnvironment) = request;
        var builder = new StringBuilder();
        MetadataReleaseControlService.AppendFingerprintField(builder, "requestedEnvironment", targetEnvironment);
        MetadataReleaseControlService.AppendFingerprintField(builder, "containerTarget", container.TargetId);
        MetadataReleaseControlService.AppendFingerprintField(builder, "containerCurrentImage", container.CurrentImage);
        MetadataReleaseControlService.AppendFingerprintField(builder, "containerImage", container.DesiredImage);
        MetadataReleaseControlService.AppendFingerprintField(
            builder,
            "containerRequiresApproval",
            container.RequiresExplicitApproval ? "1" : "0");
        MetadataReleaseControlService.AppendPlanFingerprintFields(builder, plan);

        return HashFingerprint(builder);
    }

    internal static string CreateOperationId(string packageId, string? idempotencyKey)
    {
        var seed = (string.IsNullOrWhiteSpace(idempotencyKey) ? packageId : idempotencyKey).Trim();
        if (string.IsNullOrWhiteSpace(seed))
        {
            return $"coordinated-release-{Guid.NewGuid():N}";
        }

        return MetadataReleaseControlService.CreateHashedOperationId("coordinated-release", seed);
    }

    private void EnsureDurableStoreConfigured()
    {
        if (_workflowStore == null)
        {
            throw new ServiceUnavailableException("Coordinated release operations require PostgreSQL-backed durable storage.");
        }
    }
}
