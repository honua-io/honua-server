// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane.Executors;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class OpsFindingsService
{
    internal const string RuleStuckExecutionJob = "execution-job-stuck";

    private static void EvaluateStuckJobs(
        DateTimeOffset now,
        OpsFindingsOptions options,
        IReadOnlyList<ExecutionJobRecord> activeJobs,
        List<OpsFinding> findings)
    {
        var policy = new StuckJobRequeuePolicy(
            TimeSpan.FromMinutes(Math.Max(1, options.StuckJobGraceMinutes)),
            Math.Max(1, options.StuckJobMaxRequeueAttempts));

        foreach (var job in activeJobs)
        {
            var decision = StuckJobRequeueGuard.Evaluate(job, now, policy);
            if (!decision.IsStuck)
            {
                continue;
            }

            findings.Add(BuildStuckJobFinding(now, job, decision));
        }
    }

    private static OpsFinding BuildStuckJobFinding(
        DateTimeOffset now,
        ExecutionJobRecord job,
        StuckJobRequeueDecision decision)
    {
        var subject = new OpsFindingSubject
        {
            OperationId = job.OperationId,
            WorkloadId = job.Spec.WorkloadName,
        };

        var action = decision.IsEligible
            ? new OpsFindingRecommendedAction
            {
                Kind = OperationClass.AdminConfigChange,
                ActionDiscriminator = OpsActionNames.RequeueStuckJob,
                AutoSafe = false,
                BlastRadius = 1,
                Summary = $"Requeue stuck execution job '{job.OperationId}'.",
                Reason = $"Execution job '{job.OperationId}' exceeded its heartbeat window and grace period.",
                ExecutionPayload = OpsActionExecutionPayloads.RequeueStuckJob(job.OperationId),
            }
            : null;

        var explanation = decision.IsEligible
            ? $"Execution job '{job.OperationId}' ({job.Spec.WorkloadName}) has an expired heartbeat past the grace period on attempt {job.AttemptCount}/{decision.MaxAttempts}. Requeueing returns it to Queued with cleared claim fields."
            : $"Execution job '{job.OperationId}' ({job.Spec.WorkloadName}) appears stuck, but automatic requeue is refused ({decision.Reason}). Investigate before intervening manually.";

        return new OpsFinding
        {
            Id = OpsFindingId.Create(RuleStuckExecutionJob, subject),
            Rule = RuleStuckExecutionJob,
            Severity = OpsFindingSeverity.Warning,
            Title = decision.IsEligible
                ? "Execution job heartbeat is stuck"
                : "Execution job is stuck and cannot be safely requeued",
            Explanation = explanation,
            DetectedAt = now,
            Subject = subject,
            EvidenceRefs = [$"execution-job:{job.OperationId}"],
            RecommendedAction = action,
        };
    }
}
