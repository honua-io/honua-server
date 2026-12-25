// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;

namespace Honua.Server.Features.Operations;

// An approved agent.tool-call runs its tool on the approving person's request. Before the tool runs, every
// operation it performs is held to what the proposing agent may do: its granted scopes, its authority ceiling
// and the deployment's policy for that operation. For the agent, the person's one approval covers only the
// approval an agent's change always needs; a deployment rule that refuses the agent the operation or asks for
// its own approval stops the call before anything is written. For the approving person, the same approval
// covers what the tool then runs, so a step of the call never files a second proposal.
internal sealed class AgentToolCallReplayAuthority(IServiceProvider services, OperationPolicyContext proposer)
{
    public async Task EnsurePermittedAsync(ApprovedToolCall call, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(call.Arguments);
        var operations = call.Tool.ResolveReplayedOperations(document.RootElement);
        foreach (var operation in operations)
        {
            if (await RefusalAsync(operation, cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                throw Refused(call.Tool, $"may not run {operation.OperationId}, because {refusal}");
            }
        }

        if (await SourceJobRefusalAsync(call, document.RootElement, cancellationToken).ConfigureAwait(false) is { } jobRefusal)
        {
            throw Refused(call.Tool, jobRefusal);
        }
    }

    private static GeoprocessingPreconditionFailedException Refused(IMcpApprovedReplayTool tool, string reason)
        => new($"{tool.Name} did not run: the proposing agent {reason}.");

    private Task<string?> SourceJobRefusalAsync(ApprovedToolCall call, JsonElement arguments, CancellationToken cancellationToken)
        => call.Tool.SourceJobId(arguments) is { } jobId
            ? new ProposerSourceJobAccess(services).RefusalAsync(jobId, proposer, cancellationToken)
            : Task.FromResult<string?>(null);

    private async Task<string?> RefusalAsync(ReplayedOperation operation, CancellationToken cancellationToken)
    {
        if (OperationScopeMapping.ExceedsScopeAuthority(operation.Scope, proposer))
        {
            return "it is outside the scopes the agent was granted";
        }

        var descriptor = await services.GetRequiredService<IOperationCatalog>()
            .GetDescriptorAsync(operation.OperationId, cancellationToken).ConfigureAwait(false)
            ?? StagedImportOperation.FindPolicyDescriptor(operation.OperationId);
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

    // Evaluated for execution, the built-in agent rule turns an allowed change into the one approval this call
    // already has, which also hides a deployment rule asking for its own approval. The policy keeps the
    // configured decision for a preview, so a preview of the same request, with the proposer's own roles,
    // shows that rule.
    private async Task<string?> PolicyRefusalAsync(OperationDescriptor descriptor, CancellationToken cancellationToken)
    {
        var policy = services.GetRequiredService<IOperationPolicyDecisionPoint>();
        var request = new OperationRequest { OperationId = descriptor.OperationId };
        var execution = await policy.EvaluateAsync(descriptor, request, proposer, cancellationToken).ConfigureAwait(false);
        if (execution.Kind != PolicyDecisionKind.Allow && !AgentApprovalRule.IsDecision(execution))
        {
            return Describe(execution);
        }

        var configured = await policy.EvaluateAsync(descriptor, request with { DryRun = true }, proposer, cancellationToken)
            .ConfigureAwait(false);
        return configured.Kind == PolicyDecisionKind.Allow ? null : Describe(configured);
    }

    private static string Describe(PolicyDecision decision)
        => $"the deployment's policy decides {decision.Kind}: {decision.Reason}";
}
