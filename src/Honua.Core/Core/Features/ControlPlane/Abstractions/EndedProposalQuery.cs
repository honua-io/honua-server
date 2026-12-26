// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;

namespace Honua.Core.Features.ControlPlane.Abstractions;

public sealed record EndedProposalQuery(OperationProposalStatus Status, OperationClass? Kind, int Limit)
{
    public string? RequestedBy { get; init; }

    // Null lists the proposals of every owner.
    public ProposalOwnerScope? Owner { get; init; }
}

public sealed record ProposalOwnerScope(string? TenantId)
{
    public bool IncludesUnowned { get; init; }
}

public static class OperationProposalStatuses
{
    public static bool HasEnded(OperationProposalStatus status) => status is OperationProposalStatus.Succeeded
        or OperationProposalStatus.Failed
        or OperationProposalStatus.Rejected
        or OperationProposalStatus.RolledBack
        or OperationProposalStatus.Cancelled
        or OperationProposalStatus.Expired;
}
