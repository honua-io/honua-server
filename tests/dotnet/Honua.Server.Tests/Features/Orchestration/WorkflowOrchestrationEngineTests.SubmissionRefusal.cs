// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Geoprocessing;
using Honua.Server.Features.Orchestration;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Orchestration;

public sealed partial class WorkflowOrchestrationEngineTests
{
    [UnitTest]
    public async Task ReconcileWorkflowRun_StepSubmissionRefusal_PreservesRefusalMessageAndCode()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        harness.JobService.OnSubmit = (_, _) => throw new GeoprocessingValidationException(
            "No worker runs this runtime profile.",
            "worker_missing");

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var failed = await harness.RunStore.GetAsync(run.RunId);
        Assert.NotNull(failed);
        Assert.Equal(WorkflowRunStatus.Failed, failed.Status);
        var step = Assert.Single(failed.StepStates);
        Assert.Equal(WorkflowStepStatus.Failed, step.Status);
        Assert.Equal("worker_missing", step.ErrorCode);
        Assert.Contains("No worker runs this runtime profile.", step.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("worker_missing", step.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("No worker runs this runtime profile.", failed.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("worker_missing", failed.ErrorMessage, StringComparison.Ordinal);

        var progress = await harness.Progress.GetProgressAsync<WorkflowProgress>(run.RunId);
        Assert.NotNull(progress);
        Assert.Contains("No worker runs this runtime profile.", progress.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("worker_missing", progress.ErrorMessage, StringComparison.Ordinal);
    }

    [UnitTest]
    public async Task ReconcileWorkflowRun_StepSubmissionUnexpectedFailure_KeepsGenericErrorMessage()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        harness.JobService.OnSubmit = (_, _) => throw new InvalidOperationException("internal database password leak");

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var failed = await harness.RunStore.GetAsync(run.RunId);
        Assert.NotNull(failed);
        var step = Assert.Single(failed.StepStates);
        Assert.Equal("Workflow step submission failed.", step.ErrorMessage);
        Assert.DoesNotContain("password", failed.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public async Task ReconcileWorkflowRun_StepSubmissionThrottled_WaitsAndStartsLaterWithoutConsumingAttempt()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        var attempts = 0;
        harness.JobService.OnSubmit = (_, _) => ++attempts == 1
            ? throw CreateThrottledException()
            : CreateQueuedJob(harness.Clock.GetUtcNow(), "job-after-wait");

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var waiting = await harness.RunStore.GetAsync(run.RunId);
        var waitingStep = Assert.Single(waiting!.StepStates);
        Assert.NotEqual(WorkflowRunStatus.Failed, waiting.Status);
        Assert.Equal(WorkflowStepStatus.Pending, waitingStep.Status);
        Assert.Equal(0, waitingStep.AttemptCount);
        Assert.Equal(harness.Clock.GetUtcNow().AddSeconds(15), waitingStep.NextAttemptAt);
        Assert.Equal("queue_full", waitingStep.ErrorCode);

        harness.Clock.Advance(TimeSpan.FromSeconds(16));
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var submitted = await harness.RunStore.GetAsync(run.RunId);
        var submittedStep = Assert.Single(submitted!.StepStates);
        Assert.Equal(WorkflowStepStatus.Queued, submittedStep.Status);
        Assert.Equal("job-after-wait", submittedStep.JobId);
        Assert.Equal(1, submittedStep.AttemptCount);
    }

    private static GeoprocessingAdmissionException CreateThrottledException() => new(
        Honua.Core.Features.Geoprocessing.Domain.ExecutionAdmissionOutcome.Throttled,
        Honua.Core.Features.Geoprocessing.Domain.ExecutionAdmissionDimension.Backpressure,
        "queue_full",
        "Job queue is busy.",
        retryAfterSeconds: 15);

    private static Honua.Core.Features.ControlPlane.Domain.ExecutionJobRecord CreateQueuedJob(
        DateTimeOffset now, string jobId) => new()
        {
            OperationId = jobId,
            Status = Honua.Core.Features.ControlPlane.Domain.ExecutionJobStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = new Honua.Core.Features.ControlPlane.Domain.ExecutionJobSpec
            {
                Kind = Honua.Core.Features.ControlPlane.Domain.ExecutionJobKind.Geoprocessing,
                TargetKind = Honua.Core.Features.ControlPlane.Domain.BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = jobId
            }
        };

    [UnitTest]
    public async Task ReconcileWorkflowRun_StepSubmissionDenied_FailsImmediately()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        harness.JobService.OnSubmit = (_, _) => throw new GeoprocessingAdmissionException(
            Honua.Core.Features.Geoprocessing.Domain.ExecutionAdmissionOutcome.Denied,
            Honua.Core.Features.Geoprocessing.Domain.ExecutionAdmissionDimension.Cost,
            "cost_limit",
            "Estimated cost exceeds limit.",
            retryAfterSeconds: 60);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var failed = await harness.RunStore.GetAsync(run.RunId);
        Assert.NotNull(failed);
        Assert.Equal(WorkflowRunStatus.Failed, failed.Status);
        var step = Assert.Single(failed.StepStates);
        Assert.Equal(WorkflowStepStatus.Failed, step.Status);
        Assert.Equal("cost_limit", step.ErrorCode);
    }

    [UnitTest]
    public async Task ReconcileWorkflowRun_TerminalReplayWithTransientObservationFailure_ObservesWithoutResubmit()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        var submitCalls = 0;
        harness.JobService.OnSubmit = (_, _) =>
        {
            submitCalls++;
            return CreateQueuedJob(harness.Clock.GetUtcNow(), "replayed-terminal-job") with
            {
                Status = ExecutionJobStatus.Succeeded
            };
        };
        harness.JobService.NextGetJobFailure = new InvalidOperationException("transient store hiccup");

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var afterTransient = await harness.RunStore.GetAsync(run.RunId);
        var stepAfterTransient = Assert.Single(afterTransient!.StepStates);
        Assert.Equal(WorkflowStepStatus.Running, stepAfterTransient.Status);
        Assert.Equal("replayed-terminal-job", stepAfterTransient.JobId);
        Assert.Equal(1, submitCalls);

        harness.JobService.Complete("replayed-terminal-job");
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var completed = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Succeeded, completed!.Status);
        Assert.Equal(1, submitCalls);
    }
}
