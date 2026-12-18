// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal static class ServicePublishMcpAuthorization
{
    internal const OperationSideEffectClass SideEffectClass = OperationSideEffectClass.CreatesMetadata;
    internal const OperationApprovalModel ApprovalModel = OperationApprovalModel.OperatorGate;

    internal static async Task<string> EnsureAuthorizedAndApprovedAsync(
        HttpContext httpContext,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        var authorization = await OperationAdminAuthorization.EvaluateAsync(
            httpContext,
            principal,
            SideEffectClass,
            cancellationToken).ConfigureAwait(false);
        if (!authorization.IsAuthorized)
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: "Caller is not authorized to invoke admin operations.");
        }

        // An agent's publish is routed to approval by the dispatcher's agent rule, which files a
        // proposal for a person to approve rather than refusing the call. A person replaying an
        // approved agent proposal already gave the one approval the publish needs.
        if (AgentPrincipal.IsAgent(httpContext) || McpApprovedToolCall.IsApprovedReplay(httpContext))
        {
            return authorization.AuthorizationOutcome;
        }

        var gate = httpContext.RequestServices.GetService<OperatorApprovalGate>()
            ?? throw new InvalidOperationException(
                "The operator approval gate is unavailable in this composition.");
        var approval = gate.CheckApproval(
            principal,
            new OperatorAuthorizationRequest
            {
                ResourceType = OperatorResourceType.Catalog,
                Operation = OperatorOperation.Publish,
            });
        if (approval.IsRequired)
        {
            if (string.IsNullOrWhiteSpace(approval.PolicyRef))
            {
                throw new InvalidOperationException(
                    "The operator approval evaluator required approval without a policy reference.");
            }

            throw new GeoprocessingApprovalRequiredException(approval.PolicyRef);
        }

        return authorization.AuthorizationOutcome;
    }
}
