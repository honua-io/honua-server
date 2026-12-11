// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Core.Features.ControlPlane.Abstractions;

/// <summary>
/// Resolves an awaiting proposal that can no longer be approved, before an approver or its agent reads it,
/// so it leaves the approval queue and the agent reads why.
/// </summary>
public interface IOperationProposalSettlement
{
    /// <summary>Returns the proposal as it now stands: resolved when it could no longer be approved, otherwise unchanged.</summary>
    /// <param name="proposal">The proposal being read.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The current proposal.</returns>
    Task<OperationProposal> SettleAsync(OperationProposal proposal, CancellationToken cancellationToken = default);
}
