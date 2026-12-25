// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Orchestration.Domain;
using Honua.Geoprocessing;

namespace Honua.Server.Features.Orchestration;

internal sealed partial class WorkflowOrchestrationEngine
{
    private WorkflowStepState HandleSubmissionFailure(StepSubmissionFailureContext failure)
    {
        OrchestrationLog.WorkflowStepFailed(_logger, failure.RunId, failure.State.StepId, failure.Exception.Message);
        var (newStatus, scheduledAt) = ComputeFailureDisposition(
            failure.StepDefinition, failure.State, failure.AttemptNumber, failure.Now);
        if (newStatus == WorkflowStepStatus.Pending)
        {
            OrchestrationTelemetry.StepsRetried.Add(1);
            OrchestrationLog.WorkflowStepRetrying(
                _logger, failure.RunId, failure.State.StepId, failure.AttemptNumber + 1, scheduledAt ?? failure.Now);
        }
        else
        {
            OrchestrationTelemetry.StepsCompleted.Add(
                1,
                new KeyValuePair<string, object?>(OrchestrationTelemetry.Tags.StepStatus, newStatus.ToString()));
        }

        var (errorCode, errorMessage) = DescribeSubmissionFailure(failure.Exception);
        return failure.State with
        {
            Status = newStatus,
            AttemptCount = failure.AttemptNumber,
            NextAttemptAt = scheduledAt,
            CompletedAt = IsStepTerminal(newStatus) ? failure.Now : null,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            ResolvedInputs = failure.ResolvedInputs,
            StartedAt = newStatus == WorkflowStepStatus.Pending ? null : failure.State.StartedAt,
            JobId = newStatus == WorkflowStepStatus.Pending ? null : failure.State.JobId
        };
    }

    private sealed class StepSubmissionFailureContext
    {
        public required string RunId { get; init; }
        public required WorkflowStepDefinition StepDefinition { get; init; }
        public required WorkflowStepState State { get; init; }
        public required int AttemptNumber { get; init; }
        public required DateTimeOffset Now { get; init; }
        public required Exception Exception { get; init; }
        public required IReadOnlyDictionary<string, string> ResolvedInputs { get; init; }
    }

    private static WorkflowStepState DeferThrottledStep(
        WorkflowStepState state,
        GeoprocessingAdmissionException admission,
        DateTimeOffset now)
    {
        var (errorCode, errorMessage) = DescribeSubmissionFailure(admission);
        var retryAfter = TimeSpan.FromSeconds(Math.Max(1, admission.RetryAfterSeconds));
        return state with
        {
            Status = WorkflowStepStatus.Pending,
            AttemptCount = state.AttemptCount,
            NextAttemptAt = now + retryAfter,
            CompletedAt = null,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            StartedAt = null,
            JobId = null
        };
    }
}
