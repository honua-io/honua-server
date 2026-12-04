// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Geoprocessing;

namespace Honua.Server.Features.Operations;

// An approved agent.tool-call runs its tool on the approving person's request. Before the tool runs, every
// operation it performs is held to what the proposing agent may do: its granted scopes, its authority ceiling
// and the deployment's policy for that operation. The person's one approval covers only the approval an
// agent's change always needs; a deployment rule that refuses the operation or asks for its own approval
// stops the call before anything is written.
internal sealed class AgentToolCallReplayAuthority(IServiceProvider services, OperationPolicyContext proposer)
{
    public async Task EnsurePermittedAsync(IMcpApprovedReplayTool tool, CancellationToken cancellationToken)
    {
        foreach (var operation in tool.ReplayedOperations)
        {
            if (await RefusalAsync(operation, cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                throw new GeoprocessingPreconditionFailedException(
                    $"{tool.Name} did not run: the proposing agent may not run {operation.OperationId}, because {refusal}.");
            }
        }
    }

    private async Task<string?> RefusalAsync(ReplayedOperation operation, CancellationToken cancellationToken)
    {
        if (OperationScopeMapping.ExceedsScopeAuthority(operation.Scope, proposer))
        {
            return "it is outside the scopes the agent was granted";
        }

        var descriptor = await services.GetRequiredService<IOperationCatalog>()
            .GetDescriptorAsync(operation.OperationId, cancellationToken).ConfigureAwait(false);
        if (descriptor is null)
        {
            return "it is not in the operation catalog";
        }

        var ceiling = await AgentAuthorityPolicy.EvaluateAsync(
            services.GetService<IAgentAuthorityStore>(), descriptor, proposer, cancellationToken).ConfigureAwait(false);
        return ceiling == AgentAuthorityVerdict.Denied
            ? "it is outside the agent's authority ceiling"
            : await PolicyRefusalAsync(descriptor, cancellationToken).ConfigureAwait(false);
    }

    // Evaluated as the agent, the built-in agent rule turns an allowed change into the one approval this call
    // already has, and so hides a deployment rule asking for its own approval; the second evaluation, without
    // the agent role, shows that rule.
    private async Task<string?> PolicyRefusalAsync(OperationDescriptor descriptor, CancellationToken cancellationToken)
    {
        var policy = services.GetRequiredService<IOperationPolicyDecisionPoint>();
        var request = new OperationRequest { OperationId = descriptor.OperationId };
        var asAgent = await policy.EvaluateAsync(descriptor, request, proposer, cancellationToken).ConfigureAwait(false);
        if (asAgent.Kind is PolicyDecisionKind.Deny or PolicyDecisionKind.DryRunFirst)
        {
            return $"the deployment's policy decides {asAgent.Kind}: {asAgent.Reason}";
        }

        var deploymentRule = await policy.EvaluateAsync(descriptor, request, WithoutAgentRole(), cancellationToken).ConfigureAwait(false);
        return deploymentRule.Kind == PolicyDecisionKind.Allow
            ? null
            : $"the deployment's policy decides {deploymentRule.Kind}: {deploymentRule.Reason}";
    }

    private OperationPolicyContext WithoutAgentRole() => proposer with
    {
        Roles = [.. proposer.Roles.Where(role => !string.Equals(role, AgentApprovalRule.AgentRole, StringComparison.OrdinalIgnoreCase))],
    };
}
