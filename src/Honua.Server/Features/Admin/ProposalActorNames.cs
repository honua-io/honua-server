// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

// The approver reads who asked and who decided by name: an API key's name, or a person's email or
// display name. The raw actor ids stay beside them; a name is display only, never an identifier, so a
// name that cannot be read is left out rather than failing the read. Key names come from one listing,
// never from the per-key lookup that approval uses to re-check the proposer's current authority.
internal sealed partial class ProposalActorNames(IServiceProvider services, ILogger logger, CancellationToken cancellationToken)
{
    private const string ApiKeyMarker = "api-key:";

    private readonly Dictionary<string, string?> _resolved = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<Guid, string>? _apiKeyNames;

    public static ProposalActorNames For(HttpContext context) => new(
        context.RequestServices,
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger<ProposalActorNames>(),
        context.RequestAborted);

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
            name = await LookupOrNoneAsync(actorId).ConfigureAwait(false);
            _resolved[actorId] = name;
        }

        return name;
    }

    private async Task<string?> LookupOrNoneAsync(string actorId)
    {
        try
        {
            return await LookupAsync(actorId).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogNameUnavailable(logger);
            return null;
        }
    }

    private async Task<string?> LookupAsync(string actorId)
    {
        var apiKeyStart = actorId.IndexOf(ApiKeyMarker, StringComparison.Ordinal);
        if (apiKeyStart >= 0)
        {
            return Guid.TryParse(actorId.AsSpan(apiKeyStart + ApiKeyMarker.Length), out var apiKeyId)
                && (await ApiKeyNamesAsync().ConfigureAwait(false)).TryGetValue(apiKeyId, out var apiKeyName)
                    ? apiKeyName
                    : null;
        }

        if (Subject(actorId) is not { } subject || services.GetService<IUserStore>() is not { } users)
        {
            return null;
        }

        var user = await users.GetUserByPrincipalIdAsync(subject.Id, subject.Issuer, cancellationToken).ConfigureAwait(false);
        return user is null ? null : string.IsNullOrWhiteSpace(user.Email) ? user.DisplayName : user.Email;
    }

    // Listed once per request; a failed listing is remembered too, so an outage costs one call.
    private async Task<IReadOnlyDictionary<Guid, string>> ApiKeyNamesAsync()
    {
        _apiKeyNames ??= await ListApiKeyNamesOrNoneAsync().ConfigureAwait(false);
        return _apiKeyNames;
    }

    private async Task<IReadOnlyDictionary<Guid, string>> ListApiKeyNamesOrNoneAsync()
    {
        if (services.GetService<IAdminApiKeyStore>() is not { } apiKeys)
        {
            return new Dictionary<Guid, string>();
        }

        try
        {
            var keys = await apiKeys.ListAsync(cancellationToken).ConfigureAwait(false);
            return keys.ToDictionary(static key => key.Id, static key => key.Name);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogNameUnavailable(logger);
            return new Dictionary<Guid, string>();
        }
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

    [LoggerMessage(EventId = 4668, Level = LogLevel.Warning,
        Message = "A proposal actor's display name could not be read; the proposal is shown with its actor id only.")]
    private static partial void LogNameUnavailable(ILogger logger);
}
