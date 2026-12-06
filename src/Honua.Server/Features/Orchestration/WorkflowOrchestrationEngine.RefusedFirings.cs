// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Orchestration.Domain;

namespace Honua.Server.Features.Orchestration;

internal sealed record RefusedFiring(
    string RunId,
    string Reason,
    IReadOnlyDictionary<string, string> Metadata);

internal sealed partial class WorkflowOrchestrationEngine
{
    // A refused scheduled firing still leaves a run, so the workflow's history shows why nothing ran.
    // Recording the same RunId again keeps the run already stored.
    internal async Task<WorkflowRun> RecordRefusedFiringAsync(
        WorkflowDefinition definition,
        RefusedFiring firing,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(firing);
        var now = _clock.GetUtcNow();
        var run = new WorkflowRun
        {
            RunId = firing.RunId,
            WorkflowId = definition.WorkflowId,
            Status = WorkflowRunStatus.Failed,
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = now,
            StepStates = [],
            ErrorMessage = firing.Reason,
            TriggerKind = WorkflowTriggerKind.Cron,
            Metadata = new Dictionary<string, string>(firing.Metadata, StringComparer.Ordinal),
            Audit = new OperationAuditInfo { SubmitterSecurityContext = definition.AuthorSecurityContext }
        };

        if (await _runStore.TryCreateAsync(run, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            OrchestrationLog.WorkflowRunCreated(_logger, run.RunId, definition.WorkflowId, nameof(WorkflowTriggerKind.Cron));
        }

        return run;
    }
}
