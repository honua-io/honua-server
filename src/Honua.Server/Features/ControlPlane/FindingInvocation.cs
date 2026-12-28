// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Server.Features.Operations;

namespace Honua.ControlPlane;

// A finding's stable id keys the invocation that carries its proposal. The key is not bound to the
// request, because the finding's live counts and reason change between observations of one condition.
// Once that invocation has finished, a new proposal for the condition gets an invocation of its own.
internal sealed class FindingInvocation(IOperationEnvelopeFactory factory)
{
    public async Task<OperationHandle> AcceptAsync(
        OperationClass kind,
        OperationPolicyContext context,
        CancellationToken cancellationToken)
    {
        var unbound = context with { IdempotencyRequestHash = null };
        var operationId = LegacyOperationIds.For(kind);
        var envelope = await factory.CreateAcceptedAsync(operationId, unbound, cancellationToken).ConfigureAwait(false);
        if (!IsFinished(envelope.Status) || IsConflict(envelope))
        {
            return envelope;
        }

        var renewal = unbound with { IdempotencyKey = $"{unbound.IdempotencyKey}:renewal:{Guid.NewGuid():N}" };
        return await factory.CreateAcceptedAsync(operationId, renewal, cancellationToken).ConfigureAwait(false);
    }

    // Conflict means the keyed invocation is still in flight or rejected for a root mismatch;
    // never treat it as a finished invocation and bypass idempotency with a renewal key.
    private static bool IsConflict(OperationHandle envelope) =>
        envelope.Result?.Details.TryGetValue("errorKind", out var errorKind) == true
        && string.Equals(errorKind, "conflict", StringComparison.Ordinal);

    private static bool IsFinished(OperationHandleStatus status) => status is OperationHandleStatus.Completed
        or OperationHandleStatus.Rejected
        or OperationHandleStatus.Cancelled
        or OperationHandleStatus.Failed;
}
