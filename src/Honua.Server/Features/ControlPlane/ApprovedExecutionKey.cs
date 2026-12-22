// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;

namespace Honua.ControlPlane;

internal static class ApprovedExecutionKey
{
    // A finding keeps its key while its condition lasts, so each approved proposal executes under a key of its
    // own. Otherwise the backend answers a repeated fix with the earlier, finished operation. A deploy always
    // has a key, because its operation id is derived from it and must be found again after a crash.
    internal static string? For(OperationProposal proposal)
        => OperationGateway.IsFindingProposal(proposal)
            || (proposal.Kind == OperationClass.Deploy && string.IsNullOrWhiteSpace(proposal.Audit.IdempotencyKey))
                ? proposal.ProposalId
                : proposal.Audit.IdempotencyKey;
}
