// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.ControlPlane.Restore;
using Honua.Core.Features.Guardrails.Domain;
using Microsoft.Extensions.Options;

namespace Honua.ControlPlane.Executors;

// A failed restore throws, so the gateway cannot record the operation as a success, and forward deploys pass through.
internal sealed class RestoreGuardedDeployOperationExecutor(
    DeployOperationExecutor inner,
    PreMigrationRestoreCoordinator coordinator,
    IPreMigrationRestoreAudit? audit = null,
    IOptions<RestoreCellOptions>? restoreOptions = null,
    DurableRestoreQueue? queue = null,
    IOptionsMonitor<ControlPlaneOptions>? controlPlane = null) : IOperationExecutor
{
    public OperationClass OperationClass => OperationClass.Deploy;

    public async Task<OperationProposalPlan?> PlanAsync(
        OperationGatewayRequest request,
        CancellationToken cancellationToken = default)
    {
        var plan = await inner.PlanAsync(request, cancellationToken).ConfigureAwait(false);
        var payload = DeployExecutionPayload.Parse(request.ExecutionPayload);
        if (plan is not null && payload is { Rollback: false } && !IsLocalCompose(payload) && RequiresRollbackProposal(payload))
        {
            return plan with { BlockingReasons = plan.BlockingReasons.Concat(["An undeclared or prior image requires a rollback proposal."]).ToArray(), RiskLevel = ProposalRiskLevel.High };
        }
        if (plan is null || payload is not { Rollback: true } || IsLocalCompose(payload))
        {
            return plan;
        }

        var decision = await coordinator.AssessAsync(payload, cancellationToken).ConfigureAwait(false);
        if (decision.Kind == RestoreDecisionKind.Refuse)
        {
            var reasons = plan.BlockingReasons.ToList();
            reasons.Add(FormatRefusal(decision));
            return plan with
            {
                BlockingReasons = reasons,
                RiskLevel = ProposalRiskLevel.High,
            };
        }

        if (decision.Kind == RestoreDecisionKind.RestoreBeforeStart)
        {
            var warnings = plan.Warnings.ToList();
            warnings.Add(decision.Message ?? "Restore the verified backup before the prior image starts.");
            return plan with
            {
                Warnings = warnings,
                RiskLevel = ProposalRiskLevel.High,
            };
        }

        return plan;
    }

    public async Task<string?> ExecuteAsync(
        OperationGatewayRequest request,
        string? executionPayload,
        CancellationToken cancellationToken = default)
    {
        var payload = DeployExecutionPayload.Parse(executionPayload);
        if (payload is not null && IsLocalCompose(payload))
        {
            if (queue is null) throw new InvalidOperationException(PreMigrationRestoreCodes.TransportUnavailable);
            return await queue.EnqueueAsync(request, executionPayload!, cancellationToken).ConfigureAwait(false);
        }
        if (payload is { Rollback: false } && RequiresRollbackProposal(payload))
            throw new InvalidOperationException("An undeclared or prior image requires a rollback proposal.");
        if (payload is not { Rollback: true })
        {
            return await inner.ExecuteAsync(request, executionPayload, cancellationToken).ConfigureAwait(false);
        }

        _ = restoreOptions;
        var decision = await coordinator.AssessAsync(payload, cancellationToken).ConfigureAwait(false);
        if (decision.Kind == RestoreDecisionKind.Refuse)
        {
            var code = decision.Code ?? PreMigrationRestoreCodes.BackupRequired;
            throw new PreMigrationRestoreRefusedException(code, FormatRefusal(decision));
        }
        if (decision.Kind == RestoreDecisionKind.NotRequired)
            return await inner.ExecuteAsync(request, executionPayload, cancellationToken).ConfigureAwait(false);
        if (queue is null)
            throw new InvalidOperationException(PreMigrationRestoreCodes.TransportUnavailable);
        return await queue.EnqueueAsync(request, executionPayload!, cancellationToken).ConfigureAwait(false);
    }

    // Local Compose verifies the actual project journal, image and backup inside the sidecar.
    private bool IsLocalCompose(DeployExecutionPayload payload)
        => controlPlane?.CurrentValue.DeployTargets.Any(target =>
            target.TargetKind == DeployTargetKind.LocalCompose
            && string.Equals(target.TargetId, payload.TargetId, StringComparison.Ordinal)) == true;

    private bool RequiresRollbackProposal(DeployExecutionPayload payload)
    {
        var restore = restoreOptions?.Value;
        if (restore is null || (string.IsNullOrWhiteSpace(restore.CellPrefix) && restore.Revisions.Count == 0)) return false;
        if (restore.Revisions.Any(revision => string.Equals(revision.Revision, payload.DesiredRevision, StringComparison.Ordinal))) return true;
        var options = controlPlane?.CurrentValue;
        var declared = options?.DeployTargets.FirstOrDefault(target =>
            string.Equals(target.TargetId, payload.TargetId, StringComparison.Ordinal))?.ArtifactReference;
        declared = string.IsNullOrWhiteSpace(declared) ? options?.PlatformRelease.ServingArtifactReference : declared;
        return string.IsNullOrWhiteSpace(declared) || !string.Equals(declared, payload.DesiredRevision, StringComparison.Ordinal);
    }


    public async Task<OperationBackendStatus?> GetBackendStatusAsync(
        string executionOperationId,
        CancellationToken cancellationToken = default)
    {
        var durable = queue is null ? null : await queue.GetStatusAsync(executionOperationId, cancellationToken).ConfigureAwait(false);
        if (durable is not null) return durable;
        var live = await inner.GetBackendStatusAsync(executionOperationId, cancellationToken).ConfigureAwait(false);
        if (live is not null || audit is null)
        {
            return live;
        }

        return await audit.FindAsync(executionOperationId, cancellationToken).ConfigureAwait(false);
    }

    internal static string FormatRefusal(RestoreDecision decision)
    {
        var code = decision.Code ?? PreMigrationRestoreCodes.BackupRequired;
        if (string.Equals(code, PreMigrationRestoreCodes.ReadbackIncomplete, StringComparison.Ordinal))
        {
            return $"{code}: Reader compatibility is unknown, so the prior image was not started. "
                + $"Ensure the database schema journal is readable and configure {RestoreCellOptions.SectionName}:Revisions with the prior revision's MaxSchema.";
        }

        if (string.Equals(code, PreMigrationRestoreCodes.BackupSchemaAhead, StringComparison.Ordinal)
            && decision.Message?.Contains("no schema number", StringComparison.Ordinal) == true)
        {
            return $"{code}: {decision.Message} Configure {RestoreCellOptions.SectionName}:Revisions with the prior revision's MaxSchema.";
        }

        return string.IsNullOrWhiteSpace(decision.Message)
            ? code
            : $"{code}: {decision.Message}";
    }
}

internal sealed class PreMigrationRestoreRefusedException(string code, string detail)
    : InvalidOperationException(code)
{
    public string Code { get; } = code;

    public string Detail { get; } = detail;
}

internal static class PriorImageReadiness
{
    public static async Task<bool> WaitAsync(
        Func<CancellationToken, Task<OperationBackendStatus?>> read,
        TimeSpan budget,
        TimeSpan poll,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        var deadline = DateTime.UtcNow + (budget < TimeSpan.Zero ? TimeSpan.Zero : budget);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = await read(cancellationToken).ConfigureAwait(false);
            if (status?.State == OperationBackendState.Succeeded)
            {
                return true;
            }

            if (status?.State is OperationBackendState.Failed
                or OperationBackendState.Cancelled
                or OperationBackendState.Indeterminate)
            {
                return false;
            }

            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            var remaining = deadline - DateTime.UtcNow;
            var delay = poll < remaining ? poll : remaining;
            if (delay <= TimeSpan.Zero)
            {
                return false;
            }

            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }
}
