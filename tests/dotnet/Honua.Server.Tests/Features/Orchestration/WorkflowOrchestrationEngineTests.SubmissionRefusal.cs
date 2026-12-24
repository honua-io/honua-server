// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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
}
