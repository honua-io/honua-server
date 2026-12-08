// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

// The approver reads who asked and who decided by name: an API key's name, or a person's email or
// display name. The raw actor ids stay beside them; a name is display only, never an identifier.
internal sealed class ProposalActorNames(IServiceProvider services, CancellationToken cancellationToken)
{
    private const string ApiKeyMarker = "api-key:";

    private readonly Dictionary<string, string?> _resolved = new(StringComparer.Ordinal);

    public static ProposalActorNames For(HttpContext context) => new(context.RequestServices, context.RequestAborted);

    public async Task<ProposalSummaryResponse> NameAsync(ProposalSummaryResponse summary, OperationProposal proposal)
        => summary with
        {
            RequestedByName = await ResolveAsync(proposal.RequestedBy, proposal).ConfigureAwait(false),
            RequestedByAgentName = await ResolveAsync(proposal.RequestedByAgent, proposal).ConfigureAwait(false),
        };

    public async Task<ProposalDetailResponse> NameAsync(ProposalDetailResponse detail, OperationProposal proposal)
        => detail with
        {
            RequestedByName = await ResolveAsync(proposal.RequestedBy, proposal).ConfigureAwait(false),
            RequestedByAgentName = await ResolveAsync(proposal.RequestedByAgent, proposal).ConfigureAwait(false),
            ResolvedByName = await ResolveAsync(proposal.ResolvedBy, proposal).ConfigureAwait(false),
        };

    private async Task<string?> ResolveAsync(string? actorId, OperationProposal proposal)
    {
        if (string.IsNullOrWhiteSpace(actorId))
        {
            return null;
        }

        if (proposal.HumanApproval is { ActorDisplayName: { Length: > 0 } approver } approval
            && string.Equals(approval.ActorId, actorId, StringComparison.Ordinal))
        {
            return approver;
        }

        if (!_resolved.TryGetValue(actorId, out var name))
        {
            name = await LookupAsync(actorId).ConfigureAwait(false);
            _resolved[actorId] = name;
        }

        return name;
    }

    private async Task<string?> LookupAsync(string actorId)
    {
        var apiKeyStart = actorId.IndexOf(ApiKeyMarker, StringComparison.Ordinal);
        if (apiKeyStart >= 0)
        {
            return Guid.TryParse(actorId.AsSpan(apiKeyStart + ApiKeyMarker.Length), out var apiKeyId)
                && services.GetService<IAdminApiKeyStore>() is { } apiKeys
                && await apiKeys.GetAsync(apiKeyId, cancellationToken).ConfigureAwait(false) is { } apiKey
                    ? apiKey.Name
                    : null;
        }

        if (Subject(actorId) is not { } subject || services.GetService<IUserStore>() is not { } users)
        {
            return null;
        }

        var user = await users.GetUserByPrincipalIdAsync(subject.Id, subject.Issuer, cancellationToken).ConfigureAwait(false);
        return user is null ? null : string.IsNullOrWhiteSpace(user.Email) ? user.DisplayName : user.Email;
    }

    private static (string Id, string? Issuer)? Subject(string actorId)
    {
        var parts = CanonicalSecurityActor.ResolveIdentityKey(actorId)?.Split(':');
        if (parts is not ["subject", var issuer, var subject])
        {
            return null;
        }

        var decodedIssuer = Uri.UnescapeDataString(issuer);
        return (Uri.UnescapeDataString(subject), decodedIssuer == "-" ? null : decodedIssuer);
    }
}
