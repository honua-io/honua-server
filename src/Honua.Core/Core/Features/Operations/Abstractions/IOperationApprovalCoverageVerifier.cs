// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Operations.Domain;

namespace Honua.Core.Features.Operations.Abstractions;

public sealed record OperationCoverageClaim(OperationApprovalCoverage Coverage, string OperationId, OperationPolicyContext Context);

// Decides whether an executing approved proposal covers one operation its executor submits: the proposal is
// re-read from durable state and must be executing, in the caller's tenant, and of a kind that runs the operation.
public interface IOperationApprovalCoverageVerifier
{
    Task<bool> CoversAsync(OperationCoverageClaim claim, CancellationToken cancellationToken = default);
}
