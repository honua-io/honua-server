// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Infrastructure.Authentication;

namespace Honua.Geoprocessing;

internal sealed record GeoprocessingJobProposalRequest
{
    public required AnalysisPlan Plan { get; init; }

    public string? IdempotencyKey { get; init; }

    public IReadOnlyDictionary<string, string>? ProtocolMetadata { get; init; }
}

internal sealed record GeoprocessingJobProposal(string ProposalId, string PolicyRef)
{
    public bool AlreadyFiled { get; init; }
}

internal sealed partial class GeoprocessingJobService
{
    internal const string AgentPlanExecutionPolicyRef = "operator.agent.plan-execute";

    // An agent's plan runs only after one person approves it. Submission runs every gate a direct
    // submit runs, then parks the plan on the approval lane instead of creating a job.
    public async Task<GeoprocessingJobProposal> ProposeJobAsync(
        GeoprocessingJobProposalRequest request,
        ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(principal);
        if (!AgentPrincipal.IsAgent(principal))
        {
            throw new GeoprocessingValidationException("Only an agent's plan is proposed for approval; submit it as a job instead.");
        }

        try
        {
            var metadata = ApprovedProcessDefaults.Pin(request.Plan, _processCatalog);
            foreach (var (key, value) in request.ProtocolMetadata ?? new Dictionary<string, string>())
            {
                metadata.TryAdd(key, value);
            }

            await SubmitJobAsync(request.Plan, request.IdempotencyKey, principal, metadata, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (GeoprocessingApprovalRequiredException approval) when (!string.IsNullOrWhiteSpace(approval.ProposalId))
        {
            return new GeoprocessingJobProposal(approval.ProposalId!, approval.PolicyRef) { AlreadyFiled = approval.AlreadyFiled };
        }

        throw new InvalidOperationException("An agent plan reached execution without a human approval.");
    }

    // The person who approved an agent's cancellation proposal runs it; that approval replaces
    // the interactive one a direct cancellation asks for.
    public Task CancelApprovedJobAsync(
        string jobId,
        ClaimsPrincipal approver,
        CancellationToken cancellationToken = default)
        => CancelJobCoreAsync(jobId, approver, requireApproval: false, cancellationToken: cancellationToken);
}
