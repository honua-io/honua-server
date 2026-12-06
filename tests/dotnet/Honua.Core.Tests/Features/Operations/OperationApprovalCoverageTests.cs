// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Core.Tests.OperationScopes;

// A step an approved proposal's executor runs is covered by that one approval: it runs instead of filing
// a second proposal, but only while that proposal is verifiably executing, and a denial still refuses it.
public sealed class OperationApprovalCoverageTests
{
    private const string OperationId = "service.publish";

    private static readonly OperationApprovalCoverage Coverage = new("proposal-1", "opinst-1", "plan-hash");

    private static readonly OperationPolicyContext Approver = new()
    {
        PrincipalId = "person-a",
        TenantId = "tenant-a",
        Roles = ["editor"],
        CoveringApproval = Coverage,
    };

    [UnitTest]
    public async Task Submit_StepOfAnExecutingApprovedProposal_RunsWithoutASecondApproval()
    {
        var executor = Executor();
        var dispatcher = Dispatcher(executor, RequireApproval(), CoveringVerifier());

        var result = await dispatcher.SubmitAsync(new OperationRequest { OperationId = OperationId }, Approver);

        Assert.Equal(PolicyDecisionKind.Allow, result.PolicyDecision);
        await executor.Received(1).SubmitAsync(Arg.Any<OperationRequest>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Submit_CoverageThatDoesNotVerify_IsNotRunAndStillNeedsApproval()
    {
        var executor = Executor();
        var dispatcher = Dispatcher(executor, RequireApproval(), Substitute.For<IOperationApprovalCoverageVerifier>());

        var result = await dispatcher.SubmitAsync(new OperationRequest { OperationId = OperationId }, Approver);

        Assert.Equal(PolicyDecisionKind.RequireApproval, result.PolicyDecision);
        await executor.DidNotReceive().SubmitAsync(Arg.Any<OperationRequest>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task Submit_DeniedStepOfAnApprovedProposal_IsStillDenied()
    {
        var executor = Executor();
        var deny = new PolicyDecision { Kind = PolicyDecisionKind.Deny, Reason = "operators refuse this" };
        var dispatcher = Dispatcher(executor, deny, CoveringVerifier());

        var result = await dispatcher.SubmitAsync(new OperationRequest { OperationId = OperationId }, Approver);

        Assert.Equal(PolicyDecisionKind.Deny, result.PolicyDecision);
        await executor.DidNotReceive().SubmitAsync(Arg.Any<OperationRequest>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>());
    }

    private static PolicyDecision RequireApproval()
        => new() { Kind = PolicyDecisionKind.RequireApproval, Reason = "publishes are reviewed" };

    private static OperationDispatcher Dispatcher(
        IOperationExecutor executor,
        PolicyDecision decision,
        IOperationApprovalCoverageVerifier verifier)
    {
        var policy = Substitute.For<IOperationPolicyDecisionPoint>();
        policy.EvaluateAsync(Arg.Any<IOperationDescriptor>(), Arg.Any<OperationRequest>(),
                Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>())
            .Returns(decision);
        return new OperationDispatcher(Catalog(), [executor], policy, TimeProvider.System,
            guards: new OperationActuationGuards { ApprovalCoverageVerifier = verifier });
    }

    private static IOperationApprovalCoverageVerifier CoveringVerifier()
    {
        var verifier = Substitute.For<IOperationApprovalCoverageVerifier>();
        verifier.CoversAsync(
                Arg.Is<OperationCoverageClaim>(claim => claim.Coverage == Coverage && claim.OperationId == OperationId),
                Arg.Any<CancellationToken>())
            .Returns(true);
        return verifier;
    }

    private static IOperationCatalog Catalog()
    {
        var catalog = Substitute.For<IOperationCatalog>();
        catalog.GetDescriptorAsync(OperationId, Arg.Any<CancellationToken>()).Returns(new OperationDescriptor
        {
            OperationId = OperationId,
            ProviderId = "test",
            Title = "Publish",
            Description = "Publish service",
            Category = "Publishing",
            ExecutionKind = OperationExecutionKind.Synchronous,
            ApprovalModel = OperationApprovalModel.OperatorGate,
            Policy = new OperationPolicyMetadata
            {
                BlastRadiusClass = OperationBlastRadiusClass.ServiceScope,
                SideEffectClass = OperationSideEffectClass.CreatesMetadata,
                Determinism = OperationDeterminism.Deterministic,
                SupportsDryRun = false,
            },
        });
        return catalog;
    }

    private static IOperationExecutor Executor()
    {
        var executor = Substitute.For<IOperationExecutor>();
        executor.OperationId.Returns(OperationId);
        executor.ValidateAsync(Arg.Any<OperationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new OperationValidation { IsValid = true, Status = "valid" });
        executor.SubmitAsync(Arg.Any<OperationRequest>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>())
            .Returns(call => new OperationHandle
            {
                OperationInstanceId = call.Arg<OperationPolicyContext>().OperationInstanceId!,
                OperationId = OperationId,
                CorrelationId = "corr-1",
                CreatedAt = DateTimeOffset.UnixEpoch,
                UpdatedAt = DateTimeOffset.UnixEpoch,
                Status = OperationHandleStatus.Completed,
                PolicyDecision = PolicyDecisionKind.Allow,
            });
        return executor;
    }
}
