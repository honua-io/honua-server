// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Operations.Abstractions;

namespace Honua.Server.Features.Operations;

// An approved agent.tool-call covers only the operations its tool runs, in the proposal's tenant, while that
// proposal is executing; a coverage naming any other proposal, tenant or operation covers nothing.
internal sealed class AgentToolCallCoverageVerifier(
    IOperationProposalStore proposalStore,
    IOperationApprovalReplayVerifier replayVerifier,
    IServiceProvider services) : IOperationApprovalCoverageVerifier
{
    public async Task<bool> CoversAsync(OperationCoverageClaim claim, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var coverage = claim.Coverage;
        var proposal = await proposalStore.GetAsync(coverage.ProposalId, cancellationToken).ConfigureAwait(false);
        if (proposal is null
            || !string.Equals(proposal.OperationId, McpApprovedToolCall.OperationId, StringComparison.Ordinal)
            || !MetadataV2ServicePaths.SameTenant(proposal.TenantId, claim.Context.TenantId)
            || !RunsOperation(proposal.Plan.ExecutionPayload, claim.OperationId))
        {
            return false;
        }

        return await replayVerifier
            .VerifyAsync(coverage.ProposalId, coverage.OperationInstanceId, coverage.PlanHash, cancellationToken)
            .ConfigureAwait(false);
    }

    private bool RunsOperation(string? executionPayload, string operationId)
    {
        if (string.IsNullOrWhiteSpace(executionPayload))
        {
            return false;
        }

        AgentToolCallApprovalPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize(executionPayload, AgentToolCallApprovalJsonContext.Default.AgentToolCallApprovalPayload);
        }
        catch (JsonException)
        {
            return false;
        }

        if (payload is null)
        {
            return false;
        }

        var replayedTool = services.GetServices<IMcpTool>().OfType<IMcpApprovedReplayTool>()
            .FirstOrDefault(tool => string.Equals(tool.Name, payload.ToolName, StringComparison.Ordinal));
        if (replayedTool is null)
        {
            return false;
        }

        try
        {
            using var arguments = JsonDocument.Parse(payload.Arguments);
            return replayedTool.ResolveReplayedOperations(arguments.RootElement).Any(operation =>
                string.Equals(operation.OperationId, operationId, StringComparison.Ordinal));
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
