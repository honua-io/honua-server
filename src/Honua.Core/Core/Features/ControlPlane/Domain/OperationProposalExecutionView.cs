// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Operations.Domain;

namespace Honua.Core.Features.ControlPlane.Domain;

public sealed record OperationProposalExecutionView
{
    public required string Status { get; init; }

    public string? ResolutionReason { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public static OperationProposalExecutionView From(OperationProposal proposal, OperationHandle? execution)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var view = new OperationProposalExecutionView
        {
            Status = proposal.Status.ToString(),
            ResolutionReason = proposal.ResolutionReason,
            UpdatedAt = proposal.UpdatedAt
        };
        if (execution is null || !ReportsExecution(proposal.Status, execution.Status) || string.IsNullOrWhiteSpace(proposal.ExecutionOperationId) ||
            !string.Equals(execution.OperationInstanceId, proposal.Audit.OperationInstanceId, StringComparison.Ordinal) ||
            !string.Equals(execution.ProposalId, proposal.ProposalId, StringComparison.Ordinal) ||
            !string.Equals(execution.OperationId, proposal.OperationId, StringComparison.Ordinal) ||
            !string.Equals(execution.TenantId, proposal.TenantId, StringComparison.Ordinal) ||
            !string.Equals(execution.JobId, proposal.ExecutionOperationId, StringComparison.Ordinal)) return view;

        return execution.Status is OperationHandleStatus.Completed or OperationHandleStatus.Failed or
            OperationHandleStatus.Cancelled or OperationHandleStatus.Indeterminate
            ? view with
            {
                Status = execution.Status.ToString(),
                ResolutionReason = execution.Reason ?? proposal.ResolutionReason,
                UpdatedAt = execution.UpdatedAt > proposal.UpdatedAt ? execution.UpdatedAt : proposal.UpdatedAt
            }
            : view;
    }

    // A proposal cannot record an unknown outcome, so a Failed one still reports its Indeterminate execution.
    private static bool ReportsExecution(OperationProposalStatus proposal, OperationHandleStatus execution)
        => proposal is OperationProposalStatus.Submitted or OperationProposalStatus.Reconciling
            || (proposal == OperationProposalStatus.Failed && execution == OperationHandleStatus.Indeterminate);
}
