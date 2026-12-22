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

    private readonly record struct StuckJobEvaluationContext(
        DateTimeOffset Now,
        OpsFindingsOptions Options,
        IReadOnlyList<ExecutionJobRecord> ActiveJobs);

    private static void EvaluateStuckJobs(
        StuckJobEvaluationContext context,
        List<OpsFinding> findings)
    {
        var policy = new StuckJobRequeuePolicy(
            TimeSpan.FromMinutes(Math.Max(1, context.Options.StuckJobGraceMinutes)),
            Math.Max(1, context.Options.StuckJobMaxRequeueAttempts));

        foreach (var job in context.ActiveJobs)
        {
            var decision = StuckJobRequeueGuard.Evaluate(job, context.Now, policy);
            if (!decision.IsStuck)
            {
                continue;
            }

            findings.Add(BuildStuckJobFinding(context.Now, job, decision));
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
            RecommendedAction = decision.IsEligible ? BuildStuckJobAction(job) : null,
        };
    }

    private static OpsFindingRecommendedAction BuildStuckJobAction(ExecutionJobRecord job)
        => new()
        {
            Kind = OperationClass.AdminConfigChange,
            ActionDiscriminator = OpsActionNames.RequeueStuckJob,
            AutoSafe = false,
            BlastRadius = 1,
            Summary = $"Requeue stuck execution job '{job.OperationId}'.",
            Reason = $"Execution job '{job.OperationId}' exceeded its heartbeat window and grace period.",
            ExecutionPayload = OpsActionExecutionPayloads.RequeueStuckJob(job.OperationId),
        };
}
