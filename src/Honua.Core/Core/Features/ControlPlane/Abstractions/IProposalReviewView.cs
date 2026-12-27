// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Core.Features.ControlPlane.Abstractions;

// Proposal text after credential redaction and escaping, matching the approver's review view.
public sealed record ProposalReviewContent
{
    public string Summary { get; init; } = string.Empty;

    public IReadOnlyList<string> Diff { get; init; } = [];

    public IReadOnlyList<string>? DiffWithoutExecutionPayload { get; init; }

    public IReadOnlyList<string> DryRun { get; init; } = [];

    public string? ExecutionPayload { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];

    public IReadOnlyList<string> BlockingReasons { get; init; } = [];
}

public interface IProposalReviewView
{
    ProposalReviewContent ForProposal(OperationProposal proposal);
}
