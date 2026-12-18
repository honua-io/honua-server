// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Operations.Policy;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.ControlPlane;

internal enum ProposalActorClassification
{
    Human,
    Agent,
}

internal sealed record ProposalReplayRoleContext(
    OperationProposal Proposal,
    OperationProposerApiKeyAuthority? ApiKeyAuthority,
    IServiceProvider Services)
{
    public IReadOnlyList<string>? VerifiedCurrentRoles { get; init; }
}

// Preserves sealed non-agent proposer roles across approved replay for every authentication scheme,
// keeping agent classification separate and intersecting with current credential/membership state
// so revocations narrow authority and post-proposal changes never widen it.
internal static class OperationProposalRoleAuthority
{
    internal const string InactiveProposerRefusal = "The proposing account is no longer active.";
    internal const string MembershipUnavailableRefusal = "The proposer membership authority is unavailable.";

    public static string[] NormalizeNonAgentRoles(IReadOnlyList<string>? roles)
    {
        if (roles is null || roles.Count == 0)
        {
            return [];
        }

        return roles
            .Where(static role => !string.IsNullOrWhiteSpace(role))
            .Select(static role => role.Trim())
            .Where(static role => !string.Equals(role, AgentApprovalRule.AgentRole, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static role => role, StringComparer.Ordinal)
            .ToArray();
    }

    public static string[] CombineRoles(IReadOnlyList<string>? nonAgentRoles, ProposalActorClassification classification)
    {
        var normalized = NormalizeNonAgentRoles(nonAgentRoles);
        return classification == ProposalActorClassification.Agent
            ? [.. normalized, AgentApprovalRule.AgentRole]
            : normalized;
    }

    public static ProposalActorClassification Classify(string? requestedByAgent)
        => requestedByAgent is not null ? ProposalActorClassification.Agent : ProposalActorClassification.Human;

    public static async Task<string[]> ResolveReplayRolesAsync(
        ProposalReplayRoleContext replayContext,
        CancellationToken cancellationToken)
    {
        var proposal = replayContext.Proposal;
        var actor = proposal.RequestedBy ?? proposal.RequestedByAgent;
        var sealedRoles = NormalizeNonAgentRoles(proposal.RequestedByRoles);

        if (OperationProposerApiKeyAuthority.IsApiKeyActor(actor))
        {
            return await ResolveApiKeyReplayRolesAsync(replayContext, sealedRoles, cancellationToken)
                .ConfigureAwait(false);
        }

        var effectiveNonAgentRoles = await ResolveSubjectReplayRolesAsync(replayContext, sealedRoles, cancellationToken)
            .ConfigureAwait(false);
        return CombineRoles(effectiveNonAgentRoles, Classify(proposal.RequestedByAgent));
    }

    private static async Task<string[]> ResolveApiKeyReplayRolesAsync(
        ProposalReplayRoleContext replayContext,
        string[] sealedRoles,
        CancellationToken cancellationToken)
    {
        if (replayContext.ApiKeyAuthority is null)
        {
            throw new InvalidOperationException(OperationProposerApiKeyAuthority.Refusal);
        }

        var proposal = replayContext.Proposal;
        var actor = proposal.RequestedBy ?? proposal.RequestedByAgent;
        var current = await replayContext.ApiKeyAuthority
            .GetCurrentRecordAsync(actor, cancellationToken)
            .ConfigureAwait(false);
        var keyRole = ApiKeyRole.For(current.Permissions);
        var classification = proposal.RequestedByAgent is not null
            || current.Permissions.Any(static permission =>
                string.Equals(permission.Trim(), AgentApprovalRule.AgentRole, StringComparison.OrdinalIgnoreCase))
            ? ProposalActorClassification.Agent
            : ProposalActorClassification.Human;

        // An agent API key never replays with the full human "admin" role, while administrative keys keep
        // scoped-admin-key so Production's built-in administrative-key rule still permits approved replay.
        var currentReplayRole = classification == ProposalActorClassification.Agent && ApiKeyRole.ReadsOperatorResources(keyRole)
            ? AdminApiKeyPermission.ScopedAdminRole
            : keyRole;

        var intersected = IntersectApiKeyRoles(sealedRoles, currentReplayRole, classification);
        return CombineRoles(intersected, classification);
    }

    private static string[] IntersectApiKeyRoles(
        string[] sealedRoles,
        string currentReplayRole,
        ProposalActorClassification classification)
    {
        if (sealedRoles.Length == 0)
        {
            return [currentReplayRole];
        }

        var matched = sealedRoles.Contains(currentReplayRole, StringComparer.OrdinalIgnoreCase)
            || (classification == ProposalActorClassification.Agent
                && string.Equals(currentReplayRole, AdminApiKeyPermission.ScopedAdminRole, StringComparison.OrdinalIgnoreCase)
                && sealedRoles.Any(ApiKeyRole.ReadsOperatorResources));
        return matched ? [currentReplayRole] : [];
    }

    private static async Task<string[]> ResolveSubjectReplayRolesAsync(
        ProposalReplayRoleContext replayContext,
        string[] sealedRoles,
        CancellationToken cancellationToken)
    {
        if (replayContext.VerifiedCurrentRoles is { } verifiedCurrentRoles)
        {
            return IntersectSubjectRoles(sealedRoles, verifiedCurrentRoles);
        }

        var actor = replayContext.Proposal.RequestedBy ?? replayContext.Proposal.RequestedByAgent;
        var membershipSource = replayContext.Services.GetService<IPrincipalMembershipSource>();
        if (membershipSource is null || !OperationGateway.TryParseSubjectActor(actor, out var subjectId, out var subjectIssuer))
        {
            return sealedRoles;
        }

        var membership = await LoadMembershipAsync(
            membershipSource,
            new SubjectLookup(subjectId, subjectIssuer),
            cancellationToken).ConfigureAwait(false);
        if (membership is null)
        {
            return sealedRoles;
        }

        if (!membership.IsActive)
        {
            throw new InvalidOperationException(InactiveProposerRefusal);
        }

        return IntersectSubjectRoles(sealedRoles, membership.Roles);
    }

    private static string[] IntersectSubjectRoles(string[] sealedRoles, IReadOnlyList<string> currentRoles)
    {
        if (sealedRoles.Length == 0)
        {
            return [];
        }

        var currentSet = new HashSet<string>(
            NormalizeNonAgentRoles(currentRoles),
            StringComparer.OrdinalIgnoreCase);
        return sealedRoles.Where(currentSet.Contains).ToArray();
    }

    private readonly record struct SubjectLookup(string SubjectId, string? SubjectIssuer);

    private static async Task<PrincipalMembership?> LoadMembershipAsync(
        IPrincipalMembershipSource membershipSource,
        SubjectLookup lookup,
        CancellationToken cancellationToken)
    {
        try
        {
            return await membershipSource
                .ResolveMembershipAsync(lookup.SubjectId, lookup.SubjectIssuer, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ServiceUnavailableException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidOperationException(MembershipUnavailableRefusal, ex);
        }
    }
}
