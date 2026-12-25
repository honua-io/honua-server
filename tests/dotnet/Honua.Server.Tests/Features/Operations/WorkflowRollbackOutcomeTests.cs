// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class WorkflowRollbackOutcomeTests
{
    private const string WorkflowId = "deploy-1";
    private readonly IWorkflowOperationStore _workflows = Substitute.For<IWorkflowOperationStore>();

    [UnitTheory]
    [InlineData(WorkflowOperationStatus.RolledBack, OperationHandleStatus.Completed)]
    [InlineData(WorkflowOperationStatus.RollbackRequested, OperationHandleStatus.Queued)]
    [InlineData(WorkflowOperationStatus.ManualInterventionRequired, OperationHandleStatus.Failed)]
    [InlineData(WorkflowOperationStatus.Failed, OperationHandleStatus.Failed)]
    public async Task Submit_ReportsWhatHappenedToTheWorkflow(WorkflowOperationStatus workflow, OperationHandleStatus expected)
    {
        WorkflowIs(workflow);

        var handle = await SubmitAsync();

        handle.Status.Should().Be(expected);
        handle.JobId.Should().Be(WorkflowId);
        handle.Result!.Details["workflowStatus"].Should().Be(workflow.ToString());
        WorkflowRollbackOperations.ReachedWorkflow(handle).Should().BeTrue();
        (handle.Reason is null).Should().Be(expected != OperationHandleStatus.Failed);
    }

    [UnitTheory]
    [InlineData(WorkflowOperationStatus.RollbackRequested, OperationHandleStatus.Queued)]
    [InlineData(WorkflowOperationStatus.RolledBack, OperationHandleStatus.Completed)]
    [InlineData(WorkflowOperationStatus.ManualInterventionRequired, OperationHandleStatus.Failed)]
    public async Task GetStatus_RequestedRollback_FollowsTheWorkflow(WorkflowOperationStatus later, OperationHandleStatus expected)
    {
        WorkflowIs(WorkflowOperationStatus.RollbackRequested);
        var requested = await SubmitAsync();
        WorkflowIs(later);

        (await Executor().GetStatusAsync(requested)).Status.Should().Be(expected);
    }

    [UnitTest]
    public async Task GetStatus_WorkflowNoLongerRecorded_IsUnknown()
    {
        WorkflowIs(WorkflowOperationStatus.RollbackRequested);
        var requested = await SubmitAsync();
        _workflows.GetAsync(WorkflowId, Arg.Any<CancellationToken>()).Returns((WorkflowOperationRecord?)null);

        (await Executor().GetStatusAsync(requested)).Status.Should().Be(OperationHandleStatus.Indeterminate);
    }

    private void WorkflowIs(WorkflowOperationStatus status)
        => _workflows.GetAsync(WorkflowId, Arg.Any<CancellationToken>()).Returns(new WorkflowOperationRecord
        {
            OperationId = WorkflowId,
            Kind = WorkflowOperationKind.Deploy,
            Status = status,
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
            Deploy = new DeployOperationSpec
            {
                TargetId = "serving",
                TargetKind = DeployTargetKind.AwsEcs,
                Backend = "test",
                Environment = "prod",
                TargetName = "Serving",
                DesiredRevision = "rev-2",
            },
        });

    private Task<OperationHandle> SubmitAsync() => Executor().SubmitAsync(
        new OperationRequest
        {
            OperationId = WorkflowRollbackOperations.Deploy,
            Parameters = new Dictionary<string, string?>
            {
                [WorkflowRollbackOperations.TargetOperationId] = WorkflowId,
                [WorkflowRollbackOperations.ApprovedDataAffecting] = "False",
                [WorkflowRollbackOperations.ApprovedRequiresApproval] = "False",
            },
        },
        new OperationPolicyContext { PrincipalId = "operator", OperationInstanceId = "opinst-1", CorrelationId = "corr-1" });

    private DeployRollbackOperationExecutor Executor()
        => new(
            new ServiceCollection()
                .AddSingleton(new DeployWorkflowService(
                    Substitute.For<IDeployTargetRegistry>(), [_workflows], [], Substitute.For<IOperatorApprovalEvaluator>(),
                    NullLogger<DeployWorkflowService>.Instance))
                .BuildServiceProvider(),
            TimeProvider.System);
}
