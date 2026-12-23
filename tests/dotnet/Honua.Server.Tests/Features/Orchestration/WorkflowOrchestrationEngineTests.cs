// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Server.Features.Orchestration;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Orchestration;

public sealed class WorkflowOrchestrationEngineTests
{
    private static readonly ClaimsPrincipal Operator = new(
        new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "tester") }, "TestAuth"));

    [Fact]
    [Trait("Tier", "Fast")]
    public async Task ReconcileWorkflowRun_ObservesChildInPersistedTenant_ReachesTerminalSuccess()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var requester = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "analyst"), new Claim("tenant_id", "tenant-b")], "TestAuth"));
        var accesses = 0;
        harness.JobService.OnJobAccess = principal =>
        {
            // A missing tenant models the production service's non-disclosing denial.
            if (principal.FindFirst("tenant_id")?.Value != "tenant-b")
            {
                throw new KeyNotFoundException("foreign job");
            }
            accesses++;
        };
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, requester);
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var submitted = await harness.RunStore.GetAsync(run.RunId);
        harness.JobService.Complete(submitted!.StepStates[0].JobId!);
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var terminal = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Succeeded, terminal!.Status);
        Assert.True(accesses >= 2, "observation and result retrieval both use the persisted tenant");
    }

    [Fact]
    public async Task CreateRun_MutatingStepWithoutRequestingPrincipalTier_ThrowsAndPersistsNoRun()
    {
        // The reconcile loop submits step jobs under an admin-bypassing orchestrator
        // principal, so the mutating-process tier must be evaluated against the REQUESTING
        // principal at run creation. A denial there must fail the run before any state is
        // persisted or any step job is submitted.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(
            harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        harness.JobService.DenyExecutionAuthorizationForPlanIds.Add("plan-a");

        var act = async () => await harness.Engine.CreateRunAsync(
            definition, WorkflowTriggerKind.Manual, Operator);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(act);
        Assert.Contains(harness.JobService.ExecutionAuthorizationChecked, p => p.PlanId == "plan-a");
        Assert.Empty(harness.RunStore.Snapshot);
        Assert.Empty(harness.JobService.Submitted);
    }

    [Fact]
    public async Task CreateRun_RequestingPrincipalTierAuthorized_CreatesRunAndSubmits()
    {
        // The authorized counterpart: when the requesting principal clears the execution
        // tier, the run is created and the step is submitted on the next reconcile tick.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(
            harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);

        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        Assert.Contains(harness.JobService.ExecutionAuthorizationChecked, p => p.PlanId == "plan-a");
        Assert.Single(harness.RunStore.Snapshot);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        Assert.Single(harness.JobService.Submitted);
    }

    [UnitTest]
    public async Task ReconcileWorkflowRun_RunIdUsedAgainAfterExpiry_RunsItsStepsAgain()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(
            harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var request = new WorkflowRunRequest
        {
            RunId = "wf-repeatable",
            TriggerKind = WorkflowTriggerKind.Manual,
            Principal = Operator,
        };
        await harness.Engine.CreateRunOnceAsync(definition, request, CancellationToken.None);
        await harness.Engine.ReconcileWorkflowRunAsync(request.RunId);
        var firstJob = (await harness.RunStore.GetAsync(request.RunId))!.StepStates[0].JobId;
        harness.JobService.Complete(firstJob!);
        await harness.Engine.ReconcileWorkflowRunAsync(request.RunId);
        harness.RunStore.Expire(request.RunId);
        harness.Clock.Advance(TimeSpan.FromDays(8));

        await harness.Engine.CreateRunOnceAsync(definition, request, CancellationToken.None);
        await harness.Engine.ReconcileWorkflowRunAsync(request.RunId);

        var secondJob = (await harness.RunStore.GetAsync(request.RunId))!.StepStates[0].JobId;
        Assert.NotNull(secondJob);
        Assert.NotEqual(firstJob, secondJob);
    }

    [UnitTest]
    public async Task ReconcileWorkflowRun_RunWithoutRequesterSnapshot_IsEndedWithoutTouchingItsJobs()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(
            harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);
        await harness.RunStore.SetAsync(run with
        {
            Audit = run.Audit with { SubmitterSecurityContext = null },
            StepStates = run.StepStates.Select(step => step with { Status = WorkflowStepStatus.Running, JobId = "victim-job" }).ToArray(),
        });

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var ended = (await harness.RunStore.GetAsync(run.RunId))!;
        Assert.Equal(WorkflowRunStatus.Failed, ended.Status);
        Assert.All(ended.StepStates, step => Assert.Equal(WorkflowStepStatus.Cancelled, step.Status));
        Assert.Contains(ended.Warnings, warning => warning.Contains("victim-job", StringComparison.Ordinal));
        Assert.Empty(harness.JobService.Submitted);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_ReplaysRunRequestersSecurityContextOnStepSubmission()
    {
        // Each step job is submitted under OrchestrationSystemPrincipal, which carries
        // role=admin so the reconcile loop can dispatch. If the step's row/field security
        // snapshot were captured from THAT principal, every workflow step would read with admin
        // row/field visibility — laundering away the requester's RLS predicate and field mask.
        // The engine must therefore replay the snapshot captured from the RUN REQUESTER.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(
            harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);

        var requester = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "requesting-operator"),
                new Claim(ClaimTypes.Role, "restricted-analyst"),
                new Claim("category", "test"),
            ],
            "TestAuth"));

        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, requester);
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var context = Assert.Single(harness.JobService.SubmittedSecurityContexts);
        Assert.NotNull(context);
        Assert.Contains(context!.Claims, claim => claim.Value == "restricted-analyst");
        Assert.Contains(context.Claims, claim => claim.Type == "category" && claim.Value == "test");
        Assert.DoesNotContain(context.Claims, claim => claim.Value == "admin");
    }

    [Fact]
    public async Task CreateRun_TriggeredFiring_AuthorizesTheAuthorRatherThanTheOrchestrator()
    {
        // The scheduler and event-trigger services have no requesting principal, so they
        // call in as OrchestrationSystemPrincipal — role=admin, which passes every gate. Left
        // that way, the layer/mutating check at run creation would be a no-op on every tick and
        // the publication-time check would be the only one that ever ran, going stale the moment
        // the author's grant was revoked or the referenced id rebound. Each firing must instead
        // re-authorize the AUTHOR, restored from the snapshot captured at publish.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(
            harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail) with
        {
            AuthorSecurityContext = new JobSecurityContext(
                "workflow-author",
                TenantId: "tenant-a",
                [
                    new JobSecurityClaim(ClaimTypes.Role, "restricted-analyst"),
                    new JobSecurityClaim("region", "west"),
                ]),
        };
        await harness.Definitions.TryCreateAsync(definition);

        await harness.Engine.CreateRunAsync(
            definition, WorkflowTriggerKind.Cron, OrchestrationSystemPrincipal.Create(null));

        var gated = Assert.Single(harness.JobService.ExecutionAuthorizationPrincipals);
        Assert.Equal("workflow-author", gated.Identity?.Name);
        Assert.True(gated.IsInRole("restricted-analyst"));
        Assert.Equal("west", gated.FindFirst("region")?.Value);
        Assert.Equal("tenant-a", gated.FindFirst("tenant_id")?.Value);

        // The whole point: the orchestrator's admin role is NOT what got evaluated.
        Assert.False(gated.IsInRole("admin"));
        Assert.False(gated.IsInRole("orchestrator"));
    }

    [Fact]
    public async Task CreateRun_TriggeredFiringAfterAuthorRoleRevoked_FailsClosedWithDistinctReason()
    {
        var membershipSource = new FixedMembershipSource(
            new PrincipalMembership(IsActive: true, Roles: []));
        var harness = new OrchestrationTestHarness(membershipSource);
        var definition = BuildSingleStepDefinition(
            harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail) with
        {
            AuthorSecurityContext = new JobSecurityContext(
                "workflow-author",
                TenantId: "tenant-a",
                [new JobSecurityClaim(ClaimTypes.Role, "restricted-analyst")]),
        };
        await harness.Definitions.TryCreateAsync(definition);

        var act = () => harness.Engine.CreateRunAsync(
            definition,
            WorkflowTriggerKind.Cron,
            OrchestrationSystemPrincipal.Create(null));

        var thrown = await Assert.ThrowsAsync<WorkflowDefinitionValidationException>(act);
        Assert.Contains("lost role membership", thrown.Message, StringComparison.Ordinal);
        Assert.Empty(harness.JobService.ExecutionAuthorizationPrincipals);
        Assert.Empty(harness.RunStore.Snapshot);
        Assert.Empty(harness.JobService.Submitted);
    }

    [Fact]
    public async Task CreateRun_ManualRun_StillAuthorizesTheRequestingPrincipal()
    {
        // The author redirection is scoped to triggered firings. A manual run HAS a real
        // requester, and that requester — not the definition's author — is who must be gated.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(
            harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail) with
        {
            AuthorSecurityContext = new JobSecurityContext(
                "workflow-author", TenantId: null, [new JobSecurityClaim(ClaimTypes.Role, "author-role")]),
        };
        await harness.Definitions.TryCreateAsync(definition);

        var requester = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "requesting-operator"), new Claim(ClaimTypes.Role, "requester-role")],
            "TestAuth"));

        await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, requester);

        var gated = Assert.Single(harness.JobService.ExecutionAuthorizationPrincipals);
        Assert.Same(requester, gated);
    }

    [Fact]
    public async Task CreateRun_TriggeredFiringOnLegacyDefinition_IsRefusedBeforeAnyGateRuns()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(
            harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail) with
        {
            AuthorSecurityContext = null,
        };
        await harness.Definitions.TryCreateAsync(definition);

        await Assert.ThrowsAsync<WorkflowDefinitionValidationException>(
            () => harness.Engine.CreateRunAsync(
                definition, WorkflowTriggerKind.Cron, OrchestrationSystemPrincipal.Create(null)));

        Assert.Empty(harness.JobService.ExecutionAuthorizationPrincipals);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_ChainsStepsWithArtifactBinding()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildChainedDefinition(harness.Clock.GetUtcNow());
        await harness.Definitions.TryCreateAsync(definition);

        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        // Tick 1: step A submitted.
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        Assert.Single(harness.JobService.Submitted);
        Assert.Equal("plan-a", harness.JobService.Submitted[0].PlanId);
        var submitted = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Queued, submitted!.StepStates.Single(s => s.StepId == "a").Status);

        // Step A completes with an artifact.
        var stepAState = submitted.StepStates.Single(s => s.StepId == "a");
        harness.JobService.Complete(stepAState.JobId!, new[]
        {
            new ArtifactRef
            {
                ArtifactId = "art-1",
                Kind = ArtifactKind.FeatureLayer,
                Label = "primary",
                Uri = "s3://bucket/a.parquet"
            }
        });

        // Tick 2: observe A, then submit B with resolved binding.
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        Assert.Equal(2, harness.JobService.Submitted.Count);
        var planB = harness.JobService.Submitted[1];
        Assert.Equal("plan-b", planB.PlanId);
        Assert.Equal("s3://bucket/a.parquet", planB.Steps[0].Inputs["upstream_uri"]);

        var observed = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Succeeded, observed!.StepStates.Single(s => s.StepId == "a").Status);
        Assert.Equal(WorkflowStepStatus.Queued, observed.StepStates.Single(s => s.StepId == "b").Status);
        Assert.Equal(WorkflowRunStatus.Running, observed.Status);

        // Step B completes; run goes Succeeded.
        var stepBState = observed.StepStates.Single(s => s.StepId == "b");
        harness.JobService.Complete(stepBState.JobId!);
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Succeeded, final!.Status);
        Assert.NotNull(final.CompletedAt);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_RetriesFailedStepBeforeCascading()
    {
        var harness = new OrchestrationTestHarness();
        var retryPolicy = new StepRetryPolicy
        {
            MaxAttempts = 2,
            InitialDelaySeconds = 10,
            BackoffMultiplier = 1.0,
            MaxDelaySeconds = 60
        };
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);

        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        // Submit attempt 1.
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var afterSubmit = await harness.RunStore.GetAsync(run.RunId);
        var step = afterSubmit!.StepStates[0];
        Assert.Equal(1, step.AttemptCount);

        // Fail attempt 1; reconcile should move back to Pending with NextAttemptAt.
        harness.JobService.Fail(step.JobId!, "transient");
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var afterFail = await harness.RunStore.GetAsync(run.RunId);
        var retried = afterFail!.StepStates[0];
        Assert.Equal(WorkflowStepStatus.Pending, retried.Status);
        Assert.NotNull(retried.NextAttemptAt);
        Assert.True(retried.NextAttemptAt > harness.Clock.GetUtcNow());
        Assert.Equal(1, retried.AttemptCount);

        // Advance past the backoff window; engine should resubmit with new idempotency key.
        harness.Clock.Advance(TimeSpan.FromSeconds(15));
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        Assert.Equal(2, harness.JobService.Submitted.Count);
        var afterRetry = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Queued, afterRetry!.StepStates[0].Status);
        Assert.Equal(2, afterRetry.StepStates[0].AttemptCount);

        // Attempt 2 succeeds; run terminal.
        harness.JobService.Complete(afterRetry.StepStates[0].JobId!);
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Succeeded, final!.Status);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_CascadesSkipOnlyToBoundDependentsWhenFailurePolicyIsSkip()
    {
        var harness = new OrchestrationTestHarness();
        var now = harness.Clock.GetUtcNow();
        var definition = BuildTwoStepDefinition(
            now,
            firstFailurePolicy: WorkflowStepFailurePolicy.Skip,
            firstRetryPolicy: null,
            bindDependentOnUpstream: true);
        await harness.Definitions.TryCreateAsync(definition);

        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        // Submit A.
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var afterSubmit = await harness.RunStore.GetAsync(run.RunId);
        var stepA = afterSubmit!.StepStates.Single(s => s.StepId == "a");

        // Fail A (no retry policy ⇒ immediately terminal by skip policy).
        harness.JobService.Fail(stepA.JobId!, "unrecoverable");
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        // Next reconcile propagates Skipped to the bound dependent step B and finalises run.
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.NotNull(final);
        Assert.Equal(WorkflowStepStatus.Skipped, final.StepStates.Single(s => s.StepId == "a").Status);
        Assert.Equal(WorkflowStepStatus.Skipped, final.StepStates.Single(s => s.StepId == "b").Status);
        Assert.Equal(WorkflowRunStatus.Succeeded, final.Status);
        Assert.Single(harness.JobService.Submitted);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_SkippedUpstreamWithoutBindingDoesNotCascadeSkip()
    {
        // A is Skip-policy; B only has structural DependsOn (no input binding), so per the
        // design contract B must proceed normally once A reaches its terminal skipped state.
        var harness = new OrchestrationTestHarness();
        var now = harness.Clock.GetUtcNow();
        var definition = BuildTwoStepDefinition(
            now,
            firstFailurePolicy: WorkflowStepFailurePolicy.Skip,
            firstRetryPolicy: null,
            bindDependentOnUpstream: false);
        await harness.Definitions.TryCreateAsync(definition);

        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        // Submit A.
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var afterSubmit = await harness.RunStore.GetAsync(run.RunId);
        var stepA = afterSubmit!.StepStates.Single(s => s.StepId == "a");

        // Fail A ⇒ Skipped under the skip policy.
        harness.JobService.Fail(stepA.JobId!, "unrecoverable");
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        // Reconcile again: B should now be submitted because it has no artifact binding to A.
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var afterSubmitB = await harness.RunStore.GetAsync(run.RunId);
        var stepBState = afterSubmitB!.StepStates.Single(s => s.StepId == "b");
        Assert.Equal(WorkflowStepStatus.Queued, stepBState.Status);
        Assert.NotNull(stepBState.JobId);

        // Complete B and finalise.
        harness.JobService.Complete(stepBState.JobId!);
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Skipped, final!.StepStates.Single(s => s.StepId == "a").Status);
        Assert.Equal(WorkflowStepStatus.Succeeded, final.StepStates.Single(s => s.StepId == "b").Status);
        Assert.Equal(WorkflowRunStatus.Succeeded, final.Status);
        Assert.Equal(2, harness.JobService.Submitted.Count);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_FailsRunAndCancelsDependentsWhenFailurePolicyIsFail()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildTwoStepDefinition(
            harness.Clock.GetUtcNow(),
            firstFailurePolicy: WorkflowStepFailurePolicy.Fail,
            firstRetryPolicy: null,
            bindDependentOnUpstream: false);
        await harness.Definitions.TryCreateAsync(definition);

        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var stepA = (await harness.RunStore.GetAsync(run.RunId))!.StepStates.Single(s => s.StepId == "a");
        harness.JobService.Fail(stepA.JobId!, "hard fail");

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Failed, final!.StepStates.Single(s => s.StepId == "a").Status);
        Assert.Equal(WorkflowStepStatus.Cancelled, final.StepStates.Single(s => s.StepId == "b").Status);
        Assert.Equal(WorkflowRunStatus.Failed, final.Status);
        Assert.Contains("hard fail", final.ErrorMessage);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_SubmitsJobWithOrchestrationMetadata()
    {
        // Acceptance criterion: downstream cost/rate controls can consume orchestration metadata
        // without reopening the orchestration contract. Each submitted job must carry the run
        // and step identifiers so distributed consumers can correlate parent and child jobs.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(
            harness.Clock.GetUtcNow(),
            retryPolicy: null,
            WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);

        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var metadata = Assert.Single(harness.JobService.SubmittedMetadata);
        Assert.NotNull(metadata);
        Assert.Equal(run.RunId, metadata["orchestration.runId"]);
        Assert.Equal(definition.WorkflowId, metadata["orchestration.workflowId"]);
        Assert.Equal("a", metadata["orchestration.stepId"]);
        Assert.Equal("1", metadata["orchestration.attempt"]);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_FailsRunWhenDefinitionMissing()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);

        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Definitions.DeleteAsync(definition.WorkflowId);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Failed, final!.Status);
        Assert.NotNull(final.ErrorMessage);

        // Sibling step states must become terminal so the run leaves the active
        // reconcile set exactly once and passes the persist-time terminal telemetry gate.
        Assert.All(final.StepStates, s => Assert.True(
            s.Status is WorkflowStepStatus.Cancelled
                or WorkflowStepStatus.Failed
                or WorkflowStepStatus.Succeeded
                or WorkflowStepStatus.Skipped,
            $"Step {s.StepId} was left in non-terminal state {s.Status} despite missing definition."));
        var active = await harness.RunStore.ListActiveAsync();
        Assert.DoesNotContain(active, r => r.RunId == run.RunId);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_FailsStepWhenArtifactsUnavailable_AndDownstreamBindingsExist()
    {
        // When a step's underlying job succeeds but results retrieval fails
        // (e.g. transient result-package store outage) AND downstream steps bind artifacts
        // from it, the engine must fail the step fast so the run surfaces the real cause
        // rather than later failing the dependent with a confusing selector error.
        var harness = new OrchestrationTestHarness();
        var definition = BuildChainedDefinition(harness.Clock.GetUtcNow());
        await harness.Definitions.TryCreateAsync(definition);

        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        // Tick 1: submit A.
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var afterSubmit = await harness.RunStore.GetAsync(run.RunId);
        var stepA = afterSubmit!.StepStates.Single(s => s.StepId == "a");

        // Job itself succeeds, but the next results-fetch fails transiently; step A has a
        // downstream binding in step B, so the engine must surface the failure at A.
        harness.JobService.Complete(stepA.JobId!, artifacts: Array.Empty<ArtifactRef>());
        harness.JobService.NextGetJobResultsFailure = new InvalidOperationException("result package not yet available");

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Failed, final!.StepStates.Single(s => s.StepId == "a").Status);
        // The engine surfaces a stable operator-facing message on the failed step
        // (the underlying transient result-fetch exception is logged, not embedded in
        // the step error). Assert the step is failed with that diagnostic.
        Assert.Contains(
            "job succeeded but artifact retrieval failed",
            final.StepStates.Single(s => s.StepId == "a").ErrorMessage);
        Assert.Equal(WorkflowRunStatus.Failed, final.Status);

        // Step B was gated on A's artifacts and must be cancelled, not submitted to the substrate.
        Assert.Single(harness.JobService.Submitted);
        Assert.Equal(WorkflowStepStatus.Cancelled, final.StepStates.Single(s => s.StepId == "b").Status);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_SucceedsStepWhenArtifactsUnavailable_AndNoDownstreamBindings()
    {
        // Mirror of the HIGH regression: when NO downstream step binds the successful step's
        // artifacts, a transient result-fetch failure must not terminalise the step. Artifact
        // retrieval is best-effort for steps whose outputs are not consumed downstream.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);

        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var submitted = (await harness.RunStore.GetAsync(run.RunId))!.StepStates[0];

        harness.JobService.Complete(submitted.JobId!, artifacts: Array.Empty<ArtifactRef>());
        harness.JobService.NextGetJobResultsFailure = new InvalidOperationException("result package blip");

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Succeeded, final!.StepStates[0].Status);
        Assert.Equal(WorkflowRunStatus.Succeeded, final.Status);
    }

    [Fact]
    public async Task CancelRunAsync_ReturnsLeaseContention_WhenLeaseUnavailableWithinRetryWindow()
    {
        // Admin cancel lease contention returns LeaseContention, translated to a retriable
        // 409 response without exposing an internal exception.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        // Hold the lease for longer than the cancel retry window (30 attempts × 100 ms = 3 s).
        const string leaseHolder = "blocking-reconciler";
        Assert.True(await harness.RunStore.TryAcquireLeaseAsync(
            run.RunId,
            leaseHolder,
            TimeSpan.FromMinutes(1)));

        try
        {
            var outcome = await harness.Engine.CancelRunAsync(run.RunId);
            Assert.Equal(WorkflowCancellationOutcome.LeaseContention, outcome);

            // Run must not have been mutated — a retry with the lease released should succeed.
            var unchanged = await harness.RunStore.GetAsync(run.RunId);
            Assert.NotEqual(WorkflowRunStatus.Cancelled, unchanged!.Status);
        }
        finally
        {
            await harness.RunStore.ReleaseLeaseAsync(run.RunId, leaseHolder);
        }

        var retry = await harness.Engine.CancelRunAsync(run.RunId);
        Assert.Equal(WorkflowCancellationOutcome.CancellationRequested, retry);
    }

    [Fact]
    public async Task CancelRunAsync_CascadesCancelToUnderlyingJobAndMarksStepCancelled()
    {
        // Admin cancel must cascade through the substrate so a running child job does not
        // outlive the parent workflow. The engine should call CancelJobAsync on every
        // non-terminal step and transition the run to Cancelled.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        // Tick to submit the single step and get the job id.
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var submitted = await harness.RunStore.GetAsync(run.RunId);
        var jobId = submitted!.StepStates[0].JobId;
        Assert.False(string.IsNullOrEmpty(jobId));

        // Admin cancels the run.
        var outcome = await harness.Engine.CancelRunAsync(run.RunId);
        Assert.Equal(WorkflowCancellationOutcome.CancellationRequested, outcome);

        // Reconcile must cascade cancel to the substrate and finalise the step.
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        Assert.Contains(jobId!, harness.JobService.Cancelled);
        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Cancelled, final!.Status);
        Assert.Equal(WorkflowStepStatus.Cancelled, final.StepStates[0].Status);
    }

    [Fact]
    public async Task CancelRunAsync_IsIdempotentAndReportsAlreadyCancelled()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        Assert.Equal(WorkflowCancellationOutcome.CancellationRequested, await harness.Engine.CancelRunAsync(run.RunId));
        Assert.Equal(WorkflowCancellationOutcome.AlreadyCancelled, await harness.Engine.CancelRunAsync(run.RunId));
    }

    [Fact]
    public async Task CancelRunAsync_ReturnsNotFoundForUnknownRun()
    {
        var harness = new OrchestrationTestHarness();
        Assert.Equal(WorkflowCancellationOutcome.NotFound, await harness.Engine.CancelRunAsync("missing"));
    }

    [Fact]
    public async Task CancelRunAsync_ReturnsAlreadyTerminalForSucceededRun()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var step = (await harness.RunStore.GetAsync(run.RunId))!.StepStates[0];
        harness.JobService.Complete(step.JobId!);
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        Assert.Equal(WorkflowCancellationOutcome.AlreadyTerminal, await harness.Engine.CancelRunAsync(run.RunId));
    }

    [Fact]
    public async Task ReconcileWorkflowRun_TransientObservationFailureDoesNotTerminaliseStep()
    {
        // A transient GetJobAsync exception must not surface as a permanent step
        // failure. The state should be preserved so the next reconcile observes the actual
        // job outcome. After the transport heals, the step completes normally.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        // Tick 1: submit.
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var submitted = (await harness.RunStore.GetAsync(run.RunId))!.StepStates[0];
        Assert.Equal(WorkflowStepStatus.Queued, submitted.Status);

        // Tick 2: inject a transient observation failure. Step must stay Queued with no error.
        harness.JobService.NextGetJobFailure = new InvalidOperationException("transient network blip");
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var afterTransient = await harness.RunStore.GetAsync(run.RunId);
        var transientStep = afterTransient!.StepStates[0];
        Assert.Equal(WorkflowStepStatus.Queued, transientStep.Status);
        Assert.Null(transientStep.CompletedAt);
        Assert.Null(transientStep.ErrorMessage);
        Assert.NotEqual(WorkflowRunStatus.Failed, afterTransient.Status);

        // Tick 3: transport recovers, job actually completed upstream; run finalises.
        harness.JobService.Complete(transientStep.JobId!);
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Succeeded, final!.StepStates[0].Status);
        Assert.Equal(WorkflowRunStatus.Succeeded, final.Status);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_AppendsWarning_WhenObservationFailsTransiently()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var submitted = (await harness.RunStore.GetAsync(run.RunId))!.StepStates[0];

        harness.JobService.NextGetJobFailure = new InvalidOperationException("redis timeout");
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var afterFailure = (await harness.RunStore.GetAsync(run.RunId))!;
        Assert.Single(afterFailure.Warnings);
        Assert.Contains("transient observation failure", afterFailure.Warnings[0]);
        Assert.Contains(submitted.JobId!, afterFailure.Warnings[0]);
        Assert.Equal(WorkflowStepStatus.Queued, afterFailure.StepStates[0].Status);
    }

    [Fact]
    public async Task CancelRunAsync_KeepsRunInActiveReconcileSetUntilStepsTerminate()
    {
        // Keep a cancelled run in the active reconcile index until every step is terminal
        // so the background reconciler can cascade cancellation to queued children.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var submitted = (await harness.RunStore.GetAsync(run.RunId))!;
        Assert.Equal(WorkflowStepStatus.Queued, submitted.StepStates[0].Status);

        var cancelled = await harness.Engine.CancelRunAsync(run.RunId);
        Assert.Equal(WorkflowCancellationOutcome.CancellationRequested, cancelled);

        // Run is Cancelled but its single step is still Queued. Because the step is not
        // terminal, the reconciler MUST still receive this run from ListActiveAsync.
        var activeBeforeCascade = await harness.RunStore.ListActiveAsync();
        Assert.Contains(activeBeforeCascade, r => r.RunId == run.RunId);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var final = (await harness.RunStore.GetAsync(run.RunId))!;
        Assert.Equal(WorkflowRunStatus.Cancelled, final.Status);
        Assert.Equal(WorkflowStepStatus.Cancelled, final.StepStates[0].Status);

        var activeAfterCascade = await harness.RunStore.ListActiveAsync();
        Assert.DoesNotContain(activeAfterCascade, r => r.RunId == run.RunId);
    }

    [Fact]
    public async Task CancelRunAsync_SerialisesAgainstReconcileLease()
    {
        // Cancel must hold the reconcile lease so a concurrent reconcile cannot overwrite
        // the cancellation. Verify that cancel blocks until the lease is released.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        // Simulate an in-flight reconcile by taking the lease out-of-band.
        const string leaseHolder = "test-reconciler";
        Assert.True(await harness.RunStore.TryAcquireLeaseAsync(
            run.RunId,
            leaseHolder,
            TimeSpan.FromSeconds(30)));

        var cancelTask = Task.Run(() => harness.Engine.CancelRunAsync(run.RunId));
        await Assert.ThrowsAsync<TimeoutException>(
            () => cancelTask.WaitAsync(TimeSpan.FromMilliseconds(200)));

        await harness.RunStore.ReleaseLeaseAsync(run.RunId, leaseHolder);

        var outcome = await cancelTask;
        Assert.Equal(WorkflowCancellationOutcome.CancellationRequested, outcome);

        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Cancelled, final!.Status);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_SubmitsJobWithTimeoutSecondsMetadataWhenConfigured()
    {
        // WorkflowStepDefinition.TimeoutSeconds was documented as surfaced to
        // the underlying job substrate but was not plumbed into the protocol metadata.
        // Verify it is now published so substrate adapters and cost/quota controls can
        // consume it.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinitionWithTimeout(
            harness.Clock.GetUtcNow(),
            timeoutSeconds: 600);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var metadata = Assert.Single(harness.JobService.SubmittedMetadata);
        Assert.NotNull(metadata);
        Assert.Equal("600", metadata["orchestration.timeoutSeconds"]);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_OmitsTimeoutSecondsMetadataWhenNotConfigured()
    {
        // Null or non-positive TimeoutSeconds must not stamp a bogus key — the contract
        // is "omitted when not set" so adapters can use key presence to short-circuit.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var metadata = Assert.Single(harness.JobService.SubmittedMetadata);
        Assert.NotNull(metadata);
        Assert.False(metadata.ContainsKey("orchestration.timeoutSeconds"));
    }

    [Fact]
    public async Task CancelRunAsync_RecordsWarningWhenCascadeCancelThrows()
    {
        // When the substrate rejects the cascade cancel, the step must NOT be marked Cancelled
        // because the underlying job may still be running. The next reconcile tick retries the
        // cancel; only once it succeeds does the step transition to Cancelled.
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        await harness.Engine.CancelRunAsync(run.RunId);
        harness.JobService.NextCancelJobFailure = new InvalidOperationException("substrate down");
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var afterFailedCancel = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Cancelled, afterFailedCancel!.Status);
        Assert.Equal(WorkflowStepStatus.Queued, afterFailedCancel.StepStates[0].Status);
        Assert.Contains(afterFailedCancel.Warnings, w => w.Contains("failed to cancel underlying job", StringComparison.OrdinalIgnoreCase));

        // Retry: cancel succeeds; step transitions to Cancelled.
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Cancelled, final!.Status);
        Assert.Equal(WorkflowStepStatus.Cancelled, final.StepStates[0].Status);
    }

    [Fact]
    public async Task CancelRunAsync_DoesNotAccumulateDuplicateWarnings_AcrossReconcilePasses()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        await harness.Engine.CancelRunAsync(run.RunId);

        // Fail the cancel on three consecutive reconcile ticks.
        for (var i = 0; i < 3; i++)
        {
            harness.JobService.NextCancelJobFailure = new InvalidOperationException("substrate down");
            await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        }

        var afterRepeatedFailures = await harness.RunStore.GetAsync(run.RunId);
        var cancelWarnings = afterRepeatedFailures!.Warnings
            .Where(w => w.Contains("failed to cancel underlying job", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Single(cancelWarnings);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_FinalisesLiveSteps_WhenCancelledRunDefinitionDeleted()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var submitted = (await harness.RunStore.GetAsync(run.RunId))!;
        Assert.Equal(WorkflowStepStatus.Queued, submitted.StepStates[0].Status);

        await harness.Engine.CancelRunAsync(run.RunId);
        await harness.Definitions.DeleteAsync(definition.WorkflowId);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        Assert.Contains(submitted.StepStates[0].JobId!, harness.JobService.Cancelled);
        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Cancelled, final!.Status);
        Assert.All(final.StepStates, s => Assert.True(
            s.Status is WorkflowStepStatus.Cancelled
                or WorkflowStepStatus.Failed
                or WorkflowStepStatus.Succeeded
                or WorkflowStepStatus.Skipped,
            $"Step {s.StepId} left in non-terminal state {s.Status}."));
        var active = await harness.RunStore.ListActiveAsync();
        Assert.DoesNotContain(active, r => r.RunId == run.RunId);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_CancelsLiveChildJobs_WhenDefinitionMissing()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var submitted = await harness.RunStore.GetAsync(run.RunId);
        var jobId = submitted!.StepStates[0].JobId;
        Assert.False(string.IsNullOrEmpty(jobId));

        await harness.Definitions.DeleteAsync(definition.WorkflowId);
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        Assert.Contains(jobId!, harness.JobService.Cancelled);
        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Failed, final!.Status);
        Assert.Equal(WorkflowStepStatus.Cancelled, final.StepStates[0].Status);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_DoesNotAccumulateWarnings_WhenDefinitionMissingAndCancelFailsRepeatedly()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        await harness.Definitions.DeleteAsync(definition.WorkflowId);

        for (var i = 0; i < 3; i++)
        {
            harness.JobService.NextCancelJobFailure = new InvalidOperationException("substrate down");
            await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        }

        var afterRepeated = await harness.RunStore.GetAsync(run.RunId);
        var cancelWarnings = afterRepeated!.Warnings
            .Where(w => w.Contains("failed to cancel underlying job", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Single(cancelWarnings);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_KeepsStepNonTerminal_WhenDefinitionMissingAndCancelFails()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        await harness.Definitions.DeleteAsync(definition.WorkflowId);

        harness.JobService.NextCancelJobFailure = new InvalidOperationException("substrate down");
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var afterFailedCancel = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Queued, afterFailedCancel!.StepStates[0].Status);
        Assert.Contains(afterFailedCancel.Warnings, w => w.Contains("failed to cancel"));

        var active = await harness.RunStore.ListActiveAsync();
        Assert.Contains(active, r => r.RunId == run.RunId);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Failed, final!.Status);
        Assert.Equal(WorkflowStepStatus.Cancelled, final.StepStates[0].Status);
    }

    [Fact]
    public void OrchestrationSystemPrincipal_IncludesAdminRole()
    {
        // The orchestration engine is a trusted internal component. Its synthetic principal
        // must carry the admin role so child-job cancel bypasses per-job approval gates that
        // protect interactive callers.
        var principal = OrchestrationSystemPrincipal.Create("some-operator");
        Assert.True(principal.IsInRole("admin"));
        Assert.True(principal.IsInRole("orchestrator"));
    }

    [UnitTest]
    public void OrchestrationSystemPrincipal_ForRunWithSnapshot_ActsWithTheRunTenant()
    {
        var principal = OrchestrationSystemPrincipal.ForRun(new OperationAuditInfo
        {
            RequestedBy = "requester",
            SubmitterSecurityContext = new JobSecurityContext("requester", "tenant-a", []),
        });

        Assert.True(principal.IsInRole("admin"));
        Assert.Equal("tenant-a", principal.FindFirst("tenant_id")?.Value);
    }

    [UnitTest]
    public void OrchestrationSystemPrincipal_ForRunWithoutSnapshot_HasNoAdministrativeRole()
    {
        var principal = OrchestrationSystemPrincipal.ForRun(new OperationAuditInfo { RequestedBy = "requester" });

        Assert.False(principal.IsInRole("admin"));
        Assert.True(principal.IsInRole("orchestrator"));
        Assert.Equal("requester", principal.Identity!.Name);
    }

    [Fact]
    public void OrchestrationSystemPrincipal_FallsBackToSystemIdentityWhenRequestedByIsNull()
    {
        var principal = OrchestrationSystemPrincipal.Create(null);
        Assert.Equal(OrchestrationSystemPrincipal.SystemIdentityName, principal.Identity!.Name);
        Assert.True(principal.IsInRole("admin"));
    }

    [Fact]
    public async Task ReconcileWorkflowRun_ClearsStartedAtOnRetry_SoNextAttemptStampsFresh()
    {
        var harness = new OrchestrationTestHarness();
        var retryPolicy = new StepRetryPolicy
        {
            MaxAttempts = 2,
            InitialDelaySeconds = 5,
            BackoffMultiplier = 1.0,
            MaxDelaySeconds = 60
        };
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var afterSubmit = await harness.RunStore.GetAsync(run.RunId);
        var step = afterSubmit!.StepStates[0];
        var firstStartedAt = step.StartedAt;
        Assert.NotNull(firstStartedAt);

        harness.JobService.Fail(step.JobId!, "transient");
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var afterRetryScheduled = await harness.RunStore.GetAsync(run.RunId);
        var retryStep = afterRetryScheduled!.StepStates[0];
        Assert.Equal(WorkflowStepStatus.Pending, retryStep.Status);
        Assert.Null(retryStep.StartedAt);
        Assert.Null(retryStep.JobId);

        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var afterResubmit = await harness.RunStore.GetAsync(run.RunId);
        var resubmittedStep = afterResubmit!.StepStates[0];
        Assert.NotNull(resubmittedStep.StartedAt);
        Assert.NotEqual(firstStartedAt, resubmittedStep.StartedAt);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_IdempotentReplay_SucceededJobFetchesArtifacts()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildChainedDefinition(harness.Clock.GetUtcNow());
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var afterSubmit = await harness.RunStore.GetAsync(run.RunId);
        var stepA = afterSubmit!.StepStates.Single(s => s.StepId == "a");
        Assert.Equal(WorkflowStepStatus.Queued, stepA.Status);

        harness.JobService.Complete(stepA.JobId!, new[]
        {
            new ArtifactRef
            {
                ArtifactId = "art-1",
                Kind = ArtifactKind.FeatureLayer,
                Label = "primary",
                Uri = "s3://bucket/a.parquet"
            }
        });

        var crashedRun = afterSubmit with
        {
            StepStates = afterSubmit.StepStates
                .Select(s => s.StepId == "a"
                    ? s with { Status = WorkflowStepStatus.Pending, AttemptCount = 0, JobId = null, StartedAt = null }
                    : s)
                .ToArray()
        };
        await harness.RunStore.SetAsync(crashedRun);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var afterReplay = await harness.RunStore.GetAsync(run.RunId);
        var replayedA = afterReplay!.StepStates.Single(s => s.StepId == "a");
        Assert.Equal(WorkflowStepStatus.Succeeded, replayedA.Status);
        Assert.NotNull(replayedA.CompletedAt);
        Assert.NotNull(replayedA.OutputArtifacts);
        Assert.Single(replayedA.OutputArtifacts!);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_IdempotentReplay_FailedJobAppliesRetryPolicy()
    {
        var harness = new OrchestrationTestHarness();
        var retryPolicy = new StepRetryPolicy
        {
            MaxAttempts = 2,
            InitialDelaySeconds = 10,
            BackoffMultiplier = 1.0,
            MaxDelaySeconds = 60
        };
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var afterSubmit = await harness.RunStore.GetAsync(run.RunId);
        var step = afterSubmit!.StepStates[0];

        harness.JobService.Fail(step.JobId!, "transient");

        var crashedRun = afterSubmit with
        {
            StepStates = afterSubmit.StepStates
                .Select(s => s with { Status = WorkflowStepStatus.Pending, AttemptCount = 0, JobId = null, StartedAt = null })
                .ToArray()
        };
        await harness.RunStore.SetAsync(crashedRun);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var afterReplay = await harness.RunStore.GetAsync(run.RunId);
        var replayedStep = afterReplay!.StepStates[0];
        Assert.Equal(WorkflowStepStatus.Pending, replayedStep.Status);
        Assert.NotNull(replayedStep.NextAttemptAt);
        Assert.Null(replayedStep.CompletedAt);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_FailsRunDeterministically_WhenDefinitionStepSetChangedSinceCreation()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var submitted = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Queued, submitted!.StepStates[0].Status);
        var jobId = submitted.StepStates[0].JobId;

        var mutated = definition with
        {
            Steps = definition.Steps.Concat(new[]
            {
                new WorkflowStepDefinition
                {
                    StepId = "b",
                    Plan = BuildPlan("plan-b"),
                    DependsOn = ["a"]
                }
            }).ToArray(),
            UpdatedAt = harness.Clock.GetUtcNow()
        };
        await harness.Definitions.SetAsync(mutated);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Failed, final!.Status);
        Assert.Contains("step-set changed", final.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(final.CompletedAt);
        Assert.All(final.StepStates, s => Assert.True(
            s.Status is WorkflowStepStatus.Succeeded
                or WorkflowStepStatus.Failed
                or WorkflowStepStatus.Cancelled
                or WorkflowStepStatus.Skipped,
            $"Step {s.StepId} left in non-terminal state {s.Status}."));
        Assert.Contains(jobId!, harness.JobService.Cancelled);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_KeepsStepNonTerminal_WhenStepSetMismatchAndCancelFails()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var submitted = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Queued, submitted!.StepStates[0].Status);

        var mutated = definition with
        {
            Steps = definition.Steps.Concat(new[]
            {
                new WorkflowStepDefinition
                {
                    StepId = "b",
                    Plan = BuildPlan("plan-b"),
                    DependsOn = ["a"]
                }
            }).ToArray(),
            UpdatedAt = harness.Clock.GetUtcNow()
        };
        await harness.Definitions.SetAsync(mutated);

        harness.JobService.NextCancelJobFailure = new InvalidOperationException("substrate down");
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var afterFailedCancel = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowStepStatus.Queued, afterFailedCancel!.StepStates[0].Status);
        Assert.Null(afterFailedCancel.StepStates[0].CompletedAt);
        Assert.Contains(afterFailedCancel.Warnings, w => w.Contains("failed to cancel underlying job", StringComparison.OrdinalIgnoreCase));

        var active = await harness.RunStore.ListActiveAsync();
        Assert.Contains(active, r => r.RunId == run.RunId);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Failed, final!.Status);
        Assert.All(final.StepStates, s => Assert.True(
            s.Status is WorkflowStepStatus.Succeeded
                or WorkflowStepStatus.Failed
                or WorkflowStepStatus.Cancelled
                or WorkflowStepStatus.Skipped,
            $"Step {s.StepId} left in non-terminal state {s.Status}."));
        Assert.Contains("step-set changed", final.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_DoesNotStampCompletedAt_UntilAllStepsTerminal_DuringCancellation()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        await harness.Engine.CancelRunAsync(run.RunId);

        harness.JobService.NextCancelJobFailure = new InvalidOperationException("substrate down");
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var afterPartialCleanup = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Cancelled, afterPartialCleanup!.Status);
        Assert.Equal(WorkflowStepStatus.Queued, afterPartialCleanup.StepStates[0].Status);
        Assert.Null(afterPartialCleanup.CompletedAt);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Cancelled, final!.Status);
        Assert.Equal(WorkflowStepStatus.Cancelled, final.StepStates[0].Status);
        Assert.NotNull(final.CompletedAt);
    }

    [Fact]
    public async Task CreateRunAsync_ReturnsSuccessfully_WhenProgressProjectionFails()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);

        harness.Progress.NextSetProgressFailure = new InvalidOperationException("progress store down");
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        Assert.NotNull(run);
        var persisted = await harness.RunStore.GetAsync(run.RunId);
        Assert.NotNull(persisted);
        Assert.Equal(WorkflowRunStatus.Pending, persisted.Status);
    }

    [Fact]
    public async Task CancelRunAsync_ReturnsCancellationRequested_WhenProgressProjectionFails()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        harness.Progress.NextSetProgressFailure = new InvalidOperationException("progress store down");
        var outcome = await harness.Engine.CancelRunAsync(run.RunId);

        Assert.Equal(WorkflowCancellationOutcome.CancellationRequested, outcome);
        var persisted = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Cancelled, persisted!.Status);
    }

    [Fact]
    public async Task ReconcileWorkflowRun_CompletesTerminalRunAndEmitsTelemetry_WhenProgressProjectionFails()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        var step = (await harness.RunStore.GetAsync(run.RunId))!.StepStates[0];
        harness.JobService.Complete(step.JobId!);

        harness.Progress.NextSetProgressFailure = new InvalidOperationException("progress store down");
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var final = await harness.RunStore.GetAsync(run.RunId);
        Assert.Equal(WorkflowRunStatus.Succeeded, final!.Status);
        Assert.NotNull(final.CompletedAt);
        var active = await harness.RunStore.ListActiveAsync();
        Assert.DoesNotContain(active, r => r.RunId == run.RunId);
    }

    [Fact]
    public async Task PersistRun_ProjectsCancellingPhase_WhenCancelCleanupInProgress()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);
        await harness.Engine.CancelRunAsync(run.RunId);

        harness.JobService.NextCancelJobFailure = new InvalidOperationException("substrate down");
        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var progress = await harness.Progress.GetProgressAsync<WorkflowProgress>(run.RunId);
        Assert.NotNull(progress);
        Assert.Equal(OperationStatus.Processing, progress.Status);
        Assert.Equal("Cancelling", progress.CurrentPhase);

        await harness.Engine.ReconcileWorkflowRunAsync(run.RunId);

        var finalProgress = await harness.Progress.GetProgressAsync<WorkflowProgress>(run.RunId);
        Assert.NotNull(finalProgress);
        Assert.Equal(OperationStatus.Cancelled, finalProgress.Status);
        Assert.Equal("Cancelled", finalProgress.CurrentPhase);
    }

    [UnitTest]
    public async Task ReconcileWorkflowRun_StepSubmissionRefusal_PreservesRefusalMessageAndCode()
    {
        var harness = new OrchestrationTestHarness();
        var definition = BuildSingleStepDefinition(harness.Clock.GetUtcNow(), retryPolicy: null, WorkflowStepFailurePolicy.Fail);
        await harness.Definitions.TryCreateAsync(definition);
        var run = await harness.Engine.CreateRunAsync(definition, WorkflowTriggerKind.Manual, Operator);

        harness.JobService.OnSubmit = (_, _) => throw new Honua.Geoprocessing.GeoprocessingValidationException(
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

    private static WorkflowDefinition BuildChainedDefinition(DateTimeOffset now)
    {
        var stepA = new WorkflowStepDefinition
        {
            StepId = "a",
            Plan = BuildPlan("plan-a"),
        };
        var stepB = new WorkflowStepDefinition
        {
            StepId = "b",
            DependsOn = new[] { "a" },
            Plan = BuildPlan("plan-b"),
            InputBindings = new[]
            {
                new StepInputBinding
                {
                    SourceStepId = "a",
                    SourceArtifactSelector = "artifact:primary",
                    TargetInputKey = "upstream_uri"
                }
            }
        };

        return new WorkflowDefinition
        {
            WorkflowId = "wf-chain",
            Name = "chained",
            Steps = new[] { stepA, stepB },
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private static WorkflowDefinition BuildSingleStepDefinition(
        DateTimeOffset now,
        StepRetryPolicy? retryPolicy,
        WorkflowStepFailurePolicy failurePolicy)
        => new()
        {
            WorkflowId = "wf-single",
            Name = "single",
            Steps = new[]
            {
                new WorkflowStepDefinition
                {
                    StepId = "a",
                    Plan = BuildPlan("plan-a"),
                    RetryPolicy = retryPolicy,
                    FailurePolicy = failurePolicy
                }
            },
            CreatedAt = now,
            UpdatedAt = now
        };

    private static WorkflowDefinition BuildSingleStepDefinitionWithTimeout(
        DateTimeOffset now,
        int timeoutSeconds)
        => new()
        {
            WorkflowId = "wf-single-timeout",
            Name = "single-timeout",
            Steps = new[]
            {
                new WorkflowStepDefinition
                {
                    StepId = "a",
                    Plan = BuildPlan("plan-a"),
                    TimeoutSeconds = timeoutSeconds
                }
            },
            CreatedAt = now,
            UpdatedAt = now
        };

    private static WorkflowDefinition BuildTwoStepDefinition(
        DateTimeOffset now,
        WorkflowStepFailurePolicy firstFailurePolicy,
        StepRetryPolicy? firstRetryPolicy,
        bool bindDependentOnUpstream = false)
    {
        var bindings = bindDependentOnUpstream
            ? new[]
            {
                new StepInputBinding
                {
                    SourceStepId = "a",
                    SourceArtifactSelector = "artifact:0",
                    TargetInputKey = "upstream_uri"
                }
            }
            : Array.Empty<StepInputBinding>();

        return new()
        {
            WorkflowId = "wf-cascade",
            Name = "cascade",
            Steps = new[]
            {
                new WorkflowStepDefinition
                {
                    StepId = "a",
                    Plan = BuildPlan("plan-a"),
                    RetryPolicy = firstRetryPolicy,
                    FailurePolicy = firstFailurePolicy
                },
                new WorkflowStepDefinition
                {
                    StepId = "b",
                    DependsOn = new[] { "a" },
                    Plan = BuildPlan("plan-b"),
                    InputBindings = bindings
                }
            },
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private static AnalysisPlan BuildPlan(string planId) => new()
    {
        PlanId = planId,
        IntentId = $"intent-{planId}",
        Steps = new[]
        {
            new AnalysisPlanStep
            {
                StepId = $"ap-{planId}",
                Kind = AnalysisPlanStepKind.Geoprocess,
                ProcessId = "noop"
            }
        }
    };

    private sealed class OrchestrationTestHarness
    {
        public OrchestrationTestHarness(IPrincipalMembershipSource? principalMembershipSource = null)
        {
            RunStore = new FakeWorkflowRunStore();
            Definitions = new FakeWorkflowDefinitionStore();
            Progress = new FakeProgressStore();
            JobService = new FakeWorkflowJobExecutor();
            Clock = new TestClock(new DateTimeOffset(2026, 4, 16, 12, 0, 0, TimeSpan.Zero));
            Engine = new WorkflowOrchestrationEngine(
                RunStore,
                Definitions,
                JobService,
                Progress,
                Clock,
                NullLogger<WorkflowOrchestrationEngine>.Instance,
                principalMembershipSource: principalMembershipSource);
        }

        public FakeWorkflowRunStore RunStore { get; }
        public FakeWorkflowDefinitionStore Definitions { get; }
        public FakeProgressStore Progress { get; }
        public FakeWorkflowJobExecutor JobService { get; }
        public TestClock Clock { get; }
        public WorkflowOrchestrationEngine Engine { get; }
    }

    private sealed class FixedMembershipSource(PrincipalMembership? membership)
        : IPrincipalMembershipSource
    {
        public Task<PrincipalMembership?> ResolveMembershipAsync(
            string principalId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(membership);
    }
}

internal sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now;

    public TestClock(DateTimeOffset start)
    {
        _now = start;
    }

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now = _now.Add(by);
}
