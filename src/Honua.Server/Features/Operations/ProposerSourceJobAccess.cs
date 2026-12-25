// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;

namespace Honua.Server.Features.Operations;

// The tool reads its source job as the approving person, so the agent's own access is established from the
// stored job: the agent must be its recorded submitter in the proposal's tenant.
internal sealed class ProposerSourceJobAccess(IServiceProvider services) : IMcpSourceJobAccess
{
    public async Task<string?> RefusalAsync(string jobId, OperationPolicyContext proposer, CancellationToken cancellationToken)
    {
        var job = await services.GetRequiredService<IExecutionJobStore>().GetAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job is null || !JobOwnershipSecurity.MatchesSubmitter(job.Audit, proposer.PrincipalId, proposer.TenantId))
        {
            return $"cannot be shown to read source job {jobId}, because it is not that job's recorded submitter in this tenant";
        }

        return await StillReadsJobsAsync(proposer, cancellationToken).ConfigureAwait(false)
            ? null
            : $"cannot be shown to still read source job {jobId}, because its current credential grants no job read";
    }

    // Job read comes from the agent's current credential. An API key's grants are stored, so they are read
    // again here; any other credential's grants live in a token the replay does not have, so it fails closed.
    private async Task<bool> StillReadsJobsAsync(OperationPolicyContext proposer, CancellationToken cancellationToken)
    {
        if (OperationScopeMapping.ExceedsScopeAuthority(OperatorOperation.Read, proposer)
            || !OperationProposerApiKeyAuthority.IsApiKeyActor(proposer.PrincipalId))
        {
            return false;
        }

        try
        {
            var key = await services.GetRequiredService<OperationProposerApiKeyAuthority>()
                .GetCurrentRecordAsync(proposer.PrincipalId, cancellationToken).ConfigureAwait(false);
            return ApiKeyRole.ReadsOperatorResources(ApiKeyRole.For(key.Permissions));
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
