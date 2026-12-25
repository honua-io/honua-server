// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Operations;

namespace Honua.Server.Features.Admin;

internal static class DeployControlRollbackResponses
{
    public const string RollbackNotStartedCode = "rollback-not-started";
    public const string RollbackRecordedRetryPendingCode = "rollback-recorded-retry-pending";

    public const string OutcomeOperationCreated = "operation-created";
    public const string OutcomeSkippedPinned = "skipped-pinned";
    public const string OutcomeAlreadyConverged = "already-converged";
    public const string OutcomeUnknownTreatedDivergent = "unknown-treated-divergent";
    public const string OutcomeBlocked = "blocked";
    public const string OutcomeFailed = "failed";
    public const string OutcomeIndeterminate = "indeterminate";

    public static IResult? TryCreateNotStartedProblem(WorkflowOperationRecord existing, string operationId)
    {
        if (existing.Kind != WorkflowOperationKind.Deploy || !IsRollbackNotStartable(existing))
        {
            return null;
        }

        return Results.Problem(
            title: ProblemDetailsHelpers.GetTitle(StatusCodes.Status409Conflict),
            detail: $"Deploy operation '{operationId}' is in status '{existing.Status}'; no new rollback was started.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?>
            {
                ["code"] = RollbackNotStartedCode,
                ["operationId"] = operationId,
                ["status"] = existing.Status.ToString(),
            });
    }

    public static async Task<IResult?> TryCreateRetryPendingProblemAsync(
        DeployWorkflowService deployWorkflowService,
        string operationId)
    {
        var current = await deployWorkflowService.GetAsync(operationId, CancellationToken.None).ConfigureAwait(false);
        if (!IsRollbackRecordedRetryPending(current))
        {
            return null;
        }

        return Results.Problem(
            title: ProblemDetailsHelpers.GetTitle(StatusCodes.Status502BadGateway),
            detail: $"Rollback for deploy operation '{operationId}' was recorded and will be retried, but the provider call did not confirm submission.",
            statusCode: StatusCodes.Status502BadGateway,
            extensions: new Dictionary<string, object?>
            {
                ["code"] = RollbackRecordedRetryPendingCode,
                ["operationId"] = operationId,
                ["status"] = current!.Status.ToString(),
            });
    }

    public enum RollbackApprovalMode
    {
        Standard,
        ExplicitApproval,
        Destructive,
    }

    public sealed class RollbackInvocation
    {
        public required IOperationInvoker Invoker { get; init; }
        public required DeployWorkflowService DeployWorkflowService { get; init; }
        public required OperationRequest Request { get; init; }
        public required OperationPolicyContext PolicyContext { get; init; }
    }

    public sealed class RollbackRequestSpec
    {
        public required string OperationId { get; init; }
        public string? Reason { get; init; }
        public required RollbackApprovalMode ApprovalMode { get; init; }
    }

    public static OperationRequest BuildRollbackRequest(RollbackRequestSpec spec)
    {
        var isDestructive = spec.ApprovalMode == RollbackApprovalMode.Destructive;
        var requiresApproval = spec.ApprovalMode != RollbackApprovalMode.Standard;
        return new()
        {
            OperationId = WorkflowRollbackOperations.Deploy,
            Parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [WorkflowRollbackOperations.TargetOperationId] = spec.OperationId,
                [WorkflowRollbackOperations.Reason] = spec.Reason,
                [WorkflowRollbackOperations.ApprovedDataAffecting] = isDestructive.ToString(),
                [WorkflowRollbackOperations.ApprovedRequiresApproval] = requiresApproval.ToString(),
            },
        };
    }

    public static async Task<(OperationHandle? Handle, IResult? Problem)> InvokeRollbackAsync(
        RollbackInvocation invocation,
        CancellationToken cancellationToken)
    {
        var operationId = invocation.Request.Parameters[WorkflowRollbackOperations.TargetOperationId]!;
        try
        {
            var handle = await invocation.Invoker.SubmitAsync(invocation.Request, invocation.PolicyContext, cancellationToken)
                .ConfigureAwait(false);
            return (handle, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            if (await TryCreateRetryPendingProblemAsync(invocation.DeployWorkflowService, operationId).ConfigureAwait(false) is { } retryPending)
            {
                return (null, retryPending);
            }

            throw;
        }
    }

    public static string MapConvergeOutcome(OperationGatewayOutcome gatewayOutcome)
        => MapGatewayOutcome(gatewayOutcome, OutcomeOperationCreated);

    public static string MapUnknownTargetConvergeOutcome(OperationGatewayOutcome gatewayOutcome)
        => MapGatewayOutcome(gatewayOutcome, OutcomeUnknownTreatedDivergent);

    private static string MapGatewayOutcome(OperationGatewayOutcome gatewayOutcome, string divergentOutcome)
        => gatewayOutcome switch
        {
            OperationGatewayOutcome.Executed or OperationGatewayOutcome.ProposalCreated => divergentOutcome,
            OperationGatewayOutcome.Failed => OutcomeFailed,
            OperationGatewayOutcome.Indeterminate => OutcomeIndeterminate,
            _ => OutcomeBlocked,
        };

    private static bool IsRollbackNotStartable(WorkflowOperationRecord operation)
        => operation.Status is WorkflowOperationStatus.Failed
            or WorkflowOperationStatus.ManualInterventionRequired
            or WorkflowOperationStatus.RolledBack
            || (operation.Status == WorkflowOperationStatus.RollbackRequested
                && !string.Equals(operation.CurrentPhase, DeployWorkflowService.RollbackSubmissionRetryablePhase, StringComparison.Ordinal));

    private static bool IsRollbackRecordedRetryPending(WorkflowOperationRecord? operation)
        => operation?.Status == WorkflowOperationStatus.RollbackRequested
            && string.Equals(operation.CurrentPhase, DeployWorkflowService.RollbackSubmissionRetryablePhase, StringComparison.Ordinal);
}
