// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;

namespace Honua.Ai.Protocols.Mcp;

internal static class McpCentralApprovalGate
{
    public static void EnsureApproved(HttpContext httpContext, IMcpTool tool)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(tool);

        if (tool.SideEffectClass != McpToolSideEffectClass.MutatesState)
        {
            return;
        }

        if (!AgentPrincipal.IsAgent(httpContext)
            || AdminApiKeyPermission.IsServerMintedApprovedOperation(httpContext.User))
        {
            return;
        }

        var policy = tool.ApprovalPolicy;
        var policyRef = !string.IsNullOrWhiteSpace(policy?.PolicyRef)
            ? policy.PolicyRef
            : $"operator.agent.mcp.{tool.Name}";
        var guidance = !string.IsNullOrWhiteSpace(policy?.Guidance)
            ? policy.Guidance
            : $"Agent invocation of '{tool.Name}' requires one human approval. "
                + "Submit the change as a governed proposal for human approval in Console Approvals. "
                + "Do not retry with another credential.";

        throw new GeoprocessingApprovalRequiredException(policyRef, guidance);
    }
}
