// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Mrtr;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;

namespace Honua.Ai.Protocols.Mcp;

internal static class McpCentralApprovalGate
{
    internal const string AuthorizedToolItemKey = "honua.mcp.authorized-tool";

    public static async Task EnsureToolAuthorizedAsync(
        HttpContext httpContext,
        IMcpTool tool,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(tool);

        if (httpContext.Items.TryGetValue(AuthorizedToolItemKey, out var authorizedTool)
            && string.Equals(authorizedTool as string, tool.Name, StringComparison.Ordinal))
        {
            return;
        }

        await tool.AuthorizeAsync(httpContext, cancellationToken).ConfigureAwait(false);
        httpContext.Items[AuthorizedToolItemKey] = tool.Name;
    }

    // A state-changing tool an agent calls runs only under a person's approval. A tool that can
    // file its call as a proposal does so; any other tool is refused with no side effect.
    public static async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        McpGatedToolCall call,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(call);

        var requiresApproval = RequiresHumanApproval(httpContext, call.Tool);
        if (call.Tool is IMcpProposingTool proposing && (requiresApproval || !proposing.ResumesDirectCalls))
        {
            var requester = new ApprovalRequester(
                proposing.ProposalOperationId, McpAuthorizationHelper.ResolveActorId(httpContext.User));
            if (await ApprovalContinuation.TryResumeAsync(httpContext, requester, cancellationToken).ConfigureAwait(false)
                is { } resumed)
            {
                return resumed;
            }
        }

        if (!requiresApproval)
        {
            return await call.Tool.InvokeAsync(httpContext, call.Arguments, cancellationToken).ConfigureAwait(false);
        }

        return call.Tool is IMcpProposingTool filing
            ? ApprovalContinuation.Offer(
                httpContext, await filing.ProposeAsync(httpContext, call.Arguments, cancellationToken).ConfigureAwait(false))
            : throw Refusal(call.Tool);
    }

    internal static bool RequiresHumanApproval(HttpContext httpContext, McpToolSideEffectClass sideEffectClass)
        => sideEffectClass == McpToolSideEffectClass.MutatesState
            && AgentPrincipal.IsAgent(httpContext)
            && !AdminApiKeyPermission.IsServerMintedApprovedOperation(httpContext.User);

    private static bool RequiresHumanApproval(HttpContext httpContext, IMcpTool tool)
        => RequiresHumanApproval(httpContext, tool.SideEffectClass);

    private static GeoprocessingApprovalRequiredException Refusal(IMcpTool tool)
    {
        var policy = tool.ApprovalPolicy;
        var policyRef = !string.IsNullOrWhiteSpace(policy?.PolicyRef)
            ? policy.PolicyRef
            : $"operator.agent.mcp.{tool.Name}";
        var guidance = !string.IsNullOrWhiteSpace(policy?.Guidance)
            ? policy.Guidance
            : $"Agent invocation of '{tool.Name}' requires one human approval, and this tool cannot file a proposal. "
                + "Do not retry with another credential.";

        return new GeoprocessingApprovalRequiredException(policyRef, guidance);
    }
}

internal sealed record McpGatedToolCall(IMcpTool Tool, JsonElement? Arguments);
