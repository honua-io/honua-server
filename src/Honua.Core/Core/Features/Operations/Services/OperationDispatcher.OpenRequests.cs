// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;

namespace Honua.Core.Features.Operations.Services;

public sealed partial class OperationDispatcher
{
    private const string AlreadyFiledReason =
        "This request was already filed and is still open. Nothing new was stored.";

    private async Task<OperationHandle> SubmitOnceWhileOpenAsync(
        AgentSubmission submission,
        CancellationToken cancellationToken)
    {
        if (!await FilesAnUnkeyedAgentRequestAsync(submission, cancellationToken).ConfigureAwait(false))
        {
            return await submission.SubmitAsync(submission.Context).ConfigureAwait(false);
        }

        var requests = new OpenAgentRequests(_instanceStore, _approvalBridge!, _clock);
        var requestHash = HashRequest(submission.Request, submission.Context);
        await using var turn = await requests.TakeTurnAsync(requestHash, cancellationToken).ConfigureAwait(false);
        var identity = new AgentRequestIdentity(
            submission.Request.OperationId, submission.Context.TenantId, submission.Context.PrincipalId, requestHash);
        var open = await requests.FindAsync(identity, cancellationToken).ConfigureAwait(false);
        if (open is not null)
        {
            return open with { Reason = AlreadyFiledReason };
        }

        return turn is null
            ? StillBeingFiled(submission)
            : await submission.SubmitAsync(submission.Context with { IdempotencyRequestHash = requestHash }).ConfigureAwait(false);
    }

    private async Task<bool> FilesAnUnkeyedAgentRequestAsync(AgentSubmission submission, CancellationToken cancellationToken)
    {
        var (request, context) = (submission.Request, submission.Context);
        if (_approvalBridge is null
            || request.DryRun
            || !AgentApprovalRule.IsAgent(context.Roles)
            || string.IsNullOrWhiteSpace(context.PrincipalId)
            || context.IdempotencyKey is not null
            || request.GatewayRequest is { IdempotencyKey: not null } or { ExecutionPayload: null }
            || context.OperationInstanceId is not null
            || context.ApprovedProposalId is not null
            || OperationScopeMapping.ExceedsScopeAuthority(request, context))
        {
            return false;
        }

        var descriptor = await _catalog.GetDescriptorAsync(request.OperationId, cancellationToken).ConfigureAwait(false);
        return descriptor is not null && AgentApprovalRule.RequiresApproval(descriptor);
    }

    private OperationHandle StillBeingFiled(AgentSubmission submission)
    {
        const string reason = "The same request is being filed by another call; ask again for its proposal.";
        var now = _clock.GetUtcNow();
        return new OperationHandle
        {
            OperationInstanceId = $"opinst-{Guid.NewGuid():N}",
            OperationId = submission.Request.OperationId,
            TenantId = submission.Context.TenantId,
            CorrelationId = submission.Context.CorrelationId ?? $"corr-{Guid.NewGuid():N}",
            Status = OperationHandleStatus.Failed,
            CreatedAt = now,
            UpdatedAt = now,
            Reason = reason,
            Result = new OperationResultSummary
            {
                Summary = reason,
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["statusCode"] = "409",
                    ["errorKind"] = "conflict",
                },
            },
        };
    }

    private sealed record AgentSubmission(
        OperationRequest Request,
        OperationPolicyContext Context,
        Func<OperationPolicyContext, Task<OperationHandle>> SubmitAsync);
}
