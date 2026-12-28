// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Server.Features.Orchestration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Orchestration;

[Trait("Tier", "Fast")]
public sealed class WorkflowForEachFailureBranchTests
{
    private static readonly ClaimsPrincipal Operator = new(
        new ClaimsIdentity([new Claim(ClaimTypes.Name, "tester")], "TestAuth"));

    [Fact]
    public async Task ForEachFailureBranch_WhenOneIterationFailsAndAnotherSucceeds_WaitsThenRuns()
    {
        var (engine, runStore, jobService) = await CreateForEachWithFailureBranchAsync("wf-foreach-partial-fail");
        var run = await engine.CreateRunAsync(BuildDefinition("wf-foreach-partial-fail"), WorkflowTriggerKind.Manual, Operator);

        // Tick 1: submit both iterations; failure branch waits.
        await engine.ReconcileWorkflowRunAsync(run.RunId);
        var queued = await runStore.GetAsync(run.RunId);
        var firstJob = queued!.StepStates.Single(s => s.StepId == "work::0").JobId!;
        var secondJob = queued.StepStates.Single(s => s.StepId == "work::1").JobId!;
        Assert.Equal(WorkflowStepStatus.Pending, queued.StepStates.Single(s => s.StepId == "on_fail").Status);

        // Tick 2: first fails while second is still running -> failure branch must wait until all finish.
        jobService.Fail(firstJob, "boom");
        await engine.ReconcileWorkflowRunAsync(run.RunId);
        var waiting = await runStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Pending, waiting!.StepStates.Single(s => s.StepId == "on_fail").Status);
        Assert.DoesNotContain("plan-fail", jobService.Submitted.Select(p => p.PlanId));

        // Tick 3: second succeeds -> all iterations terminal and one failed, so failure branch runs.
        jobService.Complete(secondJob);
        await engine.ReconcileWorkflowRunAsync(run.RunId);
        var runningFallback = await runStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Queued, runningFallback!.StepStates.Single(s => s.StepId == "on_fail").Status);
        Assert.Contains("plan-fail", jobService.Submitted.Select(p => p.PlanId));
    }

    [Fact]
    public async Task ForEachFailureBranch_WhenEveryIterationSucceeds_IsSkipped()
    {
        var (engine, runStore, jobService) = await CreateForEachWithFailureBranchAsync("wf-foreach-all-ok");
        var run = await engine.CreateRunAsync(BuildDefinition("wf-foreach-all-ok"), WorkflowTriggerKind.Manual, Operator);

        await engine.ReconcileWorkflowRunAsync(run.RunId);
        var queued = await runStore.GetAsync(run.RunId);
        foreach (var step in queued!.StepStates.Where(s => s.StepId.StartsWith("work::", StringComparison.Ordinal)))
        {
            jobService.Complete(step.JobId!);
        }

        await engine.ReconcileWorkflowRunAsync(run.RunId);
        var finished = await runStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Skipped, finished!.StepStates.Single(s => s.StepId == "on_fail").Status);
        Assert.DoesNotContain("plan-fail", jobService.Submitted.Select(p => p.PlanId));
    }

    [Fact]
    public async Task SingleStepFailureBranch_WhenUpstreamSucceeds_IsSkipped()
    {
        var definitions = new FakeWorkflowDefinitionStore();
        var runStore = new FakeWorkflowRunStore();
        var jobService = new FakeWorkflowJobExecutor();
        var clock = new TestClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var engine = new WorkflowOrchestrationEngine(
            runStore, definitions, jobService, new FakeProgressStore(), clock, NullLogger<WorkflowOrchestrationEngine>.Instance);
        var now = clock.GetUtcNow();
        var definition = new WorkflowDefinition
        {
            WorkflowId = "wf-single-fail",
            Name = "single-fail",
            Steps =
            [
                new WorkflowStepDefinition { StepId = "work", Plan = BuildPlan("plan-work") },
                new WorkflowStepDefinition
                {
                    StepId = "on_fail",
                    Plan = BuildPlan("plan-fail"),
                    DependsOn = ["work"],
                    FailureDependsOn = ["work"],
                },
            ],
            CreatedAt = now,
            UpdatedAt = now,
        };
        await definitions.TryCreateAsync(definition);
        var run = await engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await engine.ReconcileWorkflowRunAsync(run.RunId);
        var workJob = (await runStore.GetAsync(run.RunId))!.StepStates.Single(s => s.StepId == "work").JobId!;
        jobService.Complete(workJob);
        await engine.ReconcileWorkflowRunAsync(run.RunId);

        var finished = await runStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Skipped, finished!.StepStates.Single(s => s.StepId == "on_fail").Status);
    }

    private static async Task<(WorkflowOrchestrationEngine Engine, FakeWorkflowRunStore RunStore, FakeWorkflowJobExecutor JobService)>
        CreateForEachWithFailureBranchAsync(string workflowId)
    {
        var definitions = new FakeWorkflowDefinitionStore();
        var runStore = new FakeWorkflowRunStore();
        var jobService = new FakeWorkflowJobExecutor();
        var clock = new TestClock(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var engine = new WorkflowOrchestrationEngine(
            runStore, definitions, jobService, new FakeProgressStore(), clock, NullLogger<WorkflowOrchestrationEngine>.Instance);
        await definitions.TryCreateAsync(BuildDefinition(workflowId));
        return (engine, runStore, jobService);
    }

    private static WorkflowDefinition BuildDefinition(string workflowId)
    {
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        return new WorkflowDefinition
        {
            WorkflowId = workflowId,
            Name = workflowId,
            Steps =
            [
                new WorkflowStepDefinition
                {
                    StepId = "work",
                    Plan = BuildPlan("plan-work"),
                    ForEach = new WorkflowForEachSpec(["east", "west"]),
                },
                new WorkflowStepDefinition
                {
                    StepId = "on_fail",
                    Plan = BuildPlan("plan-fail"),
                    DependsOn = ["work"],
                    FailureDependsOn = ["work"],
                },
            ],
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private static AnalysisPlan BuildPlan(string planId) => new()
    {
        PlanId = planId,
        IntentId = $"intent-{planId}",
        Steps =
        [
            new AnalysisPlanStep
            {
                StepId = $"ap-{planId}",
                Kind = AnalysisPlanStepKind.Geoprocess,
                ProcessId = "noop",
            },
        ],
    };
}
