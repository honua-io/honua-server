// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Mrtr;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Studio.Domain;
using Honua.Geoprocessing;

namespace Honua.Ai.Protocols.Mcp.Studio;

internal abstract partial class StudioDraftToolBase
{
    protected sealed record DraftUpdateResult(StudioPackageDraft? Draft, McpToolsCallResult? Continuation)
    {
        public McpToolsCallResult ToMcpResult() => Continuation
            ?? McpToolHelpers.SuccessResult(Draft!, StudioJsonContext.Default.StudioPackageDraft);
    }

    protected static Task<McpToolsCallResult?> TryResumeUpdateAsync(
        HttpContext httpContext, ClaimsPrincipal principal, CancellationToken cancellationToken) =>
        ApprovalContinuation.TryResumeAsync(
            httpContext,
            new ApprovalRequester(StudioDraftMutationContext.UpdateOperationId, PolicyPrincipalId(principal, null))
            {
                OnCompleted = async (operation, token) =>
                {
                    // Read the stored result and recheck current draft authorization.
                    if (operation.Result?.Details?.TryGetValue("payload", out var payload) != true || payload is null)
                    {
                        throw new GeoprocessingPreconditionFailedException("The completed Studio draft result is unavailable.");
                    }

                    StudioPackageDraft draft;
                    try
                    {
                        draft = JsonSerializer.Deserialize(payload, StudioJsonContext.Default.StudioPackageDraft)
                            ?? throw new GeoprocessingPreconditionFailedException("The completed Studio draft result is unavailable.");
                    }
                    catch (JsonException)
                    {
                        throw new GeoprocessingPreconditionFailedException("The completed Studio draft result is unavailable.");
                    }

                    await RequireAuthorizedDraftAsync(
                        httpContext, principal, RequireLifecycleService(httpContext), draft.DraftId,
                        StudioAuthorizationOperation.UpdateDraft, OperatorOperation.Create, token).ConfigureAwait(false);
                    return McpToolHelpers.SuccessResult(draft, StudioJsonContext.Default.StudioPackageDraft);
                }
            }, cancellationToken);
}
