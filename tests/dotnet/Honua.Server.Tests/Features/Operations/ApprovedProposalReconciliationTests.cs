// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using IOperationExecutor = Honua.Core.Features.Operations.Abstractions.IOperationExecutor;
using LegacyExecutor = Honua.Core.Features.ControlPlane.Abstractions.IOperationExecutor;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class ApprovedProposalReconciliationTests
{
    private const string InstanceId = "opinst-1";
    private const string JobId = "job-1";
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LongAgo = Now - ApprovedProposalReconciliation.AbandonedAge;
    private readonly VolatileOperationInstanceStore _instances = new();
    private readonly IOperationExecutor _executor = Substitute.For<IOperationExecutor>();
    private OperationProposal? _written;

    // Like the real executors, answers with the status it was given for a job its backend does not know.
    public ApprovedProposalReconciliationTests()
        => _executor.GetStatusAsync(Arg.Any<OperationHandle>(), Arg.Any<CancellationToken>())
            .Returns(call => Status(call.Arg<OperationHandle>().Status));

    [UnitTheory]
    [InlineData(OperationHandleStatus.Completed, OperationProposalStatus.Succeeded, null)]
    [InlineData(OperationHandleStatus.Failed, OperationProposalStatus.Failed, "The job failed.")]
    [InlineData(OperationHandleStatus.Cancelled, OperationProposalStatus.Cancelled, "The job failed.")]
    [InlineData(OperationHandleStatus.Indeterminate, OperationProposalStatus.Failed, "The job failed.")]
    public async Task Sweep_SubmittedProposalWhoseOperationEnded_TakesItsOutcome(
        OperationHandleStatus operation, OperationProposalStatus expected, string? reason)
    {
        var instance = Instance(operation) with { JobId = JobId, Reason = operation == OperationHandleStatus.Completed ? null : "The job failed." };

        await SweepAsync(Proposal(OperationProposalStatus.Submitted, Now), instance);

        _written!.Status.Should().Be(expected);
        _written.ResolutionReason.Should().Be(reason);
        _written.ResolvedBy.Should().Be("approver");
        OperationProposalExecutionView.From(_written, instance).Status.Should().Be(
            operation == OperationHandleStatus.Completed ? "Succeeded" : operation.ToString());
    }

    [UnitTheory]
    [InlineData(OperationHandleStatus.Queued)]
    [InlineData(OperationHandleStatus.Running)]
    public async Task Sweep_SubmittedProposalWhoseJobStillRuns_IsLeftAlone(OperationHandleStatus operation)
    {
        await SweepAsync(Proposal(OperationProposalStatus.Submitted, Now.AddDays(-2)), Instance(operation) with { JobId = JobId });

        _written.Should().BeNull();
    }

    [UnitTest]
    public async Task Sweep_ExecutingProposalWithinTheExecutionWindow_IsLeftAlone()
    {
        await SweepAsync(Proposal(OperationProposalStatus.Executing, LongAgo.AddMinutes(1)), Instance(OperationHandleStatus.Accepted));

        _written.Should().BeNull();
    }

    [UnitTest]
    public async Task Sweep_ExecutingProposalWhoseOperationJustEnded_LeavesTheWriteToTheApprovalRequest()
    {
        var instance = Instance(OperationHandleStatus.Completed) with { UpdatedAt = Now.AddSeconds(-5) };

        await SweepAsync(Proposal(OperationProposalStatus.Executing, Now.AddMinutes(-10)), instance);

        _written.Should().BeNull();
    }

    [UnitTest]
    public async Task Sweep_ExecutingProposalWhoseOutcomeWriteWasLost_TakesTheOperationsOutcome()
    {
        await SweepAsync(Proposal(OperationProposalStatus.Executing, Now.AddMinutes(-10)), Instance(OperationHandleStatus.Completed));

        _written!.Status.Should().Be(OperationProposalStatus.Succeeded);
    }

    [UnitTest]
    public async Task Sweep_AbandonedExecutingProposal_FailsWithAnUnknownOutcome()
    {
        await SweepAsync(
            Proposal(OperationProposalStatus.Executing, LongAgo) with { ExecutionOperationId = null },
            Instance(OperationHandleStatus.Accepted));

        _written!.Status.Should().Be(OperationProposalStatus.Failed);
        _written.ResolutionReason.Should().Be(ApprovedProposalReconciliation.OutcomeUnknown);
        (await _instances.GetAsync(InstanceId))!.Status.Should().Be(OperationHandleStatus.Indeterminate);
    }

    [UnitTest]
    public async Task Sweep_AbandonedExecutingProposalWithAQueuedJob_FollowsTheJob()
    {
        await SweepAsync(
            Proposal(OperationProposalStatus.Executing, LongAgo) with { ExecutionOperationId = null },
            Instance(OperationHandleStatus.Queued) with { JobId = JobId });

        _written!.Status.Should().Be(OperationProposalStatus.Submitted);
        _written.ExecutionOperationId.Should().Be(JobId);
    }

    [UnitTest]
    public async Task Sweep_JustClaimedProposalWithAnOlderEndedOperation_IsLeftAlone()
    {
        await SweepAsync(Proposal(OperationProposalStatus.Executing, Now), Instance(OperationHandleStatus.Cancelled));

        _written.Should().BeNull();
    }

    [UnitTheory]
    [InlineData(OperationBackendState.Queued)]
    [InlineData(OperationBackendState.Running)]
    [InlineData(OperationBackendState.Failed)]
    public async Task Sweep_DeployJobInTheRealAdapter_IsTrackedAgain(OperationBackendState state)
    {
        var backend = Substitute.For<LegacyExecutor>();
        backend.OperationClass.Returns(OperationClass.Deploy);
        backend.GetBackendStatusAsync(JobId, Arg.Any<CancellationToken>()).Returns(new OperationBackendStatus { State = state });

        await SweepAsync(
            Proposal(OperationProposalStatus.Submitted, LongAgo),
            Instance(OperationHandleStatus.Accepted),
            new LegacyGatewayOperationAdapter(backend));

        _written.Should().BeNull();
        (await _instances.GetAsync(InstanceId))!.JobId.Should().Be(JobId);
    }

    [UnitTheory]
    [InlineData(OperationProposalStatus.Executing)]
    [InlineData(OperationProposalStatus.Submitted)]
    public async Task Sweep_JobTheBackendKnowsButTheInstanceDoesNot_IsTrackedAgain(OperationProposalStatus status)
    {
        BackendReports(OperationHandleStatus.Running);

        await SweepAsync(Proposal(status, LongAgo), Instance(OperationHandleStatus.Accepted));

        var instance = await _instances.GetAsync(InstanceId);
        instance!.Status.Should().Be(OperationHandleStatus.Queued);
        instance.JobId.Should().Be(JobId);
        (_written?.Status ?? status).Should().Be(OperationProposalStatus.Submitted);
    }

    [UnitTheory]
    [InlineData("finding-1")]
    [InlineData(null)]
    public async Task Sweep_DeployThatStartedBeforeItsIdWasRecorded_IsTrackedAgain(string? findingId)
    {
        var startedJobId = DeployWorkflowService.CreateOperationId("proposal-1");
        var claimed = ClaimedDeploy(idempotencyKey: findingId) with
        {
            AutonomyMetadata = findingId is null ? null : new OperationProposalAutonomyMetadata { FindingId = findingId, Rule = "deploy-manual-intervention" },
        };

        await SweepAsync(claimed, Instance(OperationHandleStatus.Accepted), DeployBackendWith(startedJobId));

        _written!.Status.Should().Be(OperationProposalStatus.Submitted);
        _written.ExecutionOperationId.Should().Be(startedJobId);
        (await _instances.GetAsync(InstanceId))!.JobId.Should().Be(startedJobId);
    }

    [UnitTest]
    public async Task Sweep_DeployStartedByAnotherProposalWithTheSameCallerKey_IsNotTakenOver()
    {
        var otherJobId = DeployWorkflowService.CreateOperationId("caller-key");

        await SweepAsync(ClaimedDeploy("caller-key"), Instance(OperationHandleStatus.Accepted), DeployBackendWith(otherJobId));

        _written!.Status.Should().Be(OperationProposalStatus.Failed);
        _written.ResolutionReason.Should().Be(ApprovedProposalReconciliation.OutcomeUnknown);
        (await _instances.GetAsync(InstanceId))!.JobId.Should().BeNull();
    }

    private static OperationProposal ClaimedDeploy(string? idempotencyKey)
    {
        var claimed = Proposal(OperationProposalStatus.Executing, LongAgo);
        return claimed with
        {
            ExecutionOperationId = "restore-never-queued",
            Audit = claimed.Audit with { IdempotencyKey = idempotencyKey },
        };
    }

    private static LegacyGatewayOperationAdapter DeployBackendWith(string runningJobId)
    {
        var backend = Substitute.For<LegacyExecutor>();
        backend.OperationClass.Returns(OperationClass.Deploy);
        backend.GetBackendStatusAsync(runningJobId, Arg.Any<CancellationToken>())
            .Returns(new OperationBackendStatus { State = OperationBackendState.Running });
        return new LegacyGatewayOperationAdapter(backend);
    }

    [UnitTest]
    public async Task Sweep_JobTheBackendDoesNotKnow_FailsWithAnUnknownOutcome()
    {
        BackendReports(OperationHandleStatus.Indeterminate);

        await SweepAsync(Proposal(OperationProposalStatus.Executing, LongAgo), Instance(OperationHandleStatus.Accepted));

        _written!.Status.Should().Be(OperationProposalStatus.Failed);
    }

    [UnitTest]
    public async Task Sweep_SubmittedProposalWhoseOperationRecordIsGone_FailsWithAnUnknownOutcome()
    {
        await SweepAsync(Proposal(OperationProposalStatus.Submitted, LongAgo), instance: null);

        _written!.Status.Should().Be(OperationProposalStatus.Failed);
        _written.ResolutionReason.Should().Be(ApprovedProposalReconciliation.OutcomeUnknown);
    }

    private void BackendReports(OperationHandleStatus status)
        => _executor.GetStatusAsync(Arg.Is<OperationHandle>(handle => handle.JobId == JobId), Arg.Any<CancellationToken>())
            .Returns(Status(status));

    private static OperationStatus Status(OperationHandleStatus status) => new()
    {
        OperationInstanceId = InstanceId,
        OperationId = "control-plane.deploy",
        CorrelationId = "corr-1",
        Status = status,
        CreatedAt = LongAgo,
        UpdatedAt = LongAgo,
    };

    private async Task SweepAsync(OperationProposal proposal, OperationHandle? instance, IOperationExecutor? executor = null)
    {
        if (instance is not null)
        {
            await _instances.TryCreateAsync(instance);
        }

        _executor.OperationId.Returns("control-plane.deploy");
        var proposals = Substitute.For<IOperationProposalStore>();
        proposals.TryAcquireLeaseAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(true);
        proposals.ListActiveAsync(null, Arg.Any<CancellationToken>()).Returns([proposal]);
        proposals.GetAsync(proposal.ProposalId, Arg.Any<CancellationToken>()).Returns(proposal);
        proposals.TrySetAsync(
            Arg.Do<OperationProposal>(written => _written = written), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>()).Returns(true);
        var audit = Substitute.For<IAuditLog>();
        audit.RecordAsync(Arg.Any<AuditEvent>(), Arg.Any<CancellationToken>()).Returns("audit-1");
        await using var services = new ServiceCollection()
            .AddSingleton<IOperationInstanceStore>(_instances)
            .AddScoped(_ => audit)
            .AddScoped(_ => executor ?? _executor)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var reconciler = new PlannedProposalReconciler(
            proposals, services.GetRequiredService<IServiceScopeFactory>(), new FixedTimeProvider(), NullLogger<PlannedProposalReconciler>.Instance);

        await reconciler.SweepOnceAsync();
    }

    private static OperationProposal Proposal(OperationProposalStatus status, DateTimeOffset updatedAt) => new()
    {
        ProposalId = "proposal-1",
        OperationId = "control-plane.deploy",
        Kind = OperationClass.Deploy,
        Status = status,
        Audit = new OperationAuditInfo { OperationInstanceId = InstanceId, CorrelationId = "corr-1" },
        ExecutionOperationId = JobId,
        ResolvedBy = "approver",
        CreatedAt = updatedAt,
        UpdatedAt = updatedAt,
    };

    private static OperationHandle Instance(OperationHandleStatus status) => new()
    {
        OperationInstanceId = InstanceId,
        OperationId = "control-plane.deploy",
        ProposalId = "proposal-1",
        CorrelationId = "corr-1",
        Status = status,
        CreatedAt = LongAgo,
        UpdatedAt = LongAgo,
    };

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
