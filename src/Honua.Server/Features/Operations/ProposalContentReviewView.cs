// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Server.Features.Operations;

internal sealed class ProposalContentReviewView : IProposalReviewView
{
    public ProposalReviewContent ForProposal(OperationProposal proposal)
    {
        var view = ProposalContentView.Of(proposal);
        return new ProposalReviewContent
        {
            Summary = view.Summary,
            Diff = view.Diff,
            DiffWithoutExecutionPayload = view.DiffWithoutExecutionPayload,
            DryRun = view.DryRun,
            ExecutionPayload = view.ExecutionPayload,
            Warnings = view.Warnings,
            BlockingReasons = view.BlockingReasons,
        };
    }
}
