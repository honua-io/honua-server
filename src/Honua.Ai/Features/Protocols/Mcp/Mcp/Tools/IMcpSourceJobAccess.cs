// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Operations.Domain;

namespace Honua.Ai.Protocols.Mcp.Tools;

// Decides whether an agent's call on a job can run once it is approved. The proposal and its replay ask the same question.
internal interface IMcpSourceJobAccess
{
    // Null when the proposer may act on the job; otherwise what stands in the way, as "the proposing agent ...".
    Task<string?> RefusalAsync(string jobId, OperationPolicyContext proposer, CancellationToken cancellationToken);
}
