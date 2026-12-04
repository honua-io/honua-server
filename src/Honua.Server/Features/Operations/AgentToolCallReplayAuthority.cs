// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Geoprocessing;
using Honua.Infrastructure.Security;

namespace Honua.Server.Features.Operations;

// An approved agent.tool-call runs its tool on the approving person's request. Before the tool runs, every
// operation it performs is held to what the proposing agent may do: its granted scopes, its authority ceiling
// and the deployment's policy for that operation. The person's one approval covers only the approval an
// agent's change always needs; a deployment rule that refuses the operation or asks for its own approval
// stops the call before anything is written.
internal sealed class AgentToolCallReplayAuthority(IServiceProvider services, OperationPolicyContext proposer)
{
    public async Task EnsurePermittedAsync(ApprovedToolCall call, CancellationToken cancellationToken)
    {
        foreach (var operation in call.Tool.ReplayedOperations)
        {
            if (await RefusalAsync(operation, cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                throw Refused(call.Tool, $"may not run {operation.OperationId}, because {refusal}");
            }
        }

        if (await SourceJobRefusalAsync(call, cancellationToken).ConfigureAwait(false) is { } jobRefusal)
        {
            throw Refused(call.Tool, jobRefusal);
        }
    }

    private static GeoprocessingPreconditionFailedException Refused(IMcpApprovedReplayTool tool, string reason)
        => new($"{tool.Name} did not run: the proposing agent {reason}.");

    // The tool reads its source job as the approving person, so the agent's own access is established again
    // from the stored job: the agent must be its recorded submitter in the proposal's tenant.
    private async Task<string?> SourceJobRefusalAsync(ApprovedToolCall call, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(call.Arguments);
        if (call.Tool.SourceJobId(document.RootElement) is not { } jobId)
        {
            return null;
        }

        var job = await services.GetRequiredService<IExecutionJobStore>().GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        return job is not null && JobOwnershipSecurity.MatchesSubmitter(job.Audit, proposer.PrincipalId, proposer.TenantId)
            ? null
            : $"cannot be shown to read source job {jobId}, because it is not that job's recorded submitter in this tenant";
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
