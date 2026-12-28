// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Operations;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;

namespace Honua.ControlPlane;

internal sealed partial class OperationHumanApprovalAuthority(
    IServiceScopeFactory scopes,
    IDataProtectionProvider protection,
    IConfiguration configuration,
    TimeProvider timeProvider,
    IHttpContextAccessor requestContext) : IOperationHumanApprovalVerifier
{
    internal const string CapabilityHeader = AdminHumanApprovalEndpointMetadata.CapabilityHeaderName;
    internal const string AllowSelfApprovalKey = "Operations:Approval:AllowSelfApproval";
    private const int MaximumCapabilityLength = 16384;
    private static readonly TimeSpan CapabilityLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReplayClockSkewBuffer = TimeSpan.FromMinutes(1);
    private readonly IDataProtector _protector = protection.CreateProtector("Honua.OperationHumanApproval.v1");

    public async Task<OperationHumanApprovalReview> OpenReviewAsync(
        OperationProposal proposal, HttpContext context)
    {
        ValidateBoundProposal(proposal);
        var grant = await OpenCapabilityAsync(ProposalTarget(proposal), context).ConfigureAwait(false);
        return new OperationHumanApprovalReview
        {
            TenantId = proposal.TenantId,
            ProposalId = proposal.ProposalId,
            ProposalVersion = proposal.Version,
            PlanHash = proposal.SealedPlanHash!,
            ExpiresAt = grant.ExpiresAt,
            Capability = grant.Capability,
        };
    }

    public async Task<OperationHumanApprovalEvidence> VerifyAsync(
        OperationProposal proposal, OperationProposalApprovalContext approval, CancellationToken cancellationToken = default)
    {
        ValidateBoundProposal(proposal);
        var verified = await VerifyCapabilityAsync(
            ProposalTarget(proposal), approval, cancellationToken).ConfigureAwait(false);
        return BuildEvidence(proposal, verified);
    }

    // Checks the same capability as VerifyAsync without spending its nonce, so a caller can refuse early and
    // still consume the capability exactly once right before it claims the proposal.
    internal async Task<OperationHumanApprovalEvidence> ValidateWithoutConsumingAsync(
        OperationProposal proposal, OperationProposalApprovalContext approval, CancellationToken cancellationToken = default)
    {
        ValidateBoundProposal(proposal);
        var verified = await PreviewCapabilityAsync(
            ProposalTarget(proposal), approval, cancellationToken).ConfigureAwait(false);
        return BuildEvidence(proposal, verified);
    }

    private static OperationHumanApprovalEvidence BuildEvidence(
        OperationProposal proposal, VerifiedHumanDecision verified) => new()
        {
            Version = OperationHumanApprovalEvidence.CurrentVersion,
            ActorId = verified.ActorId,
            ActorDisplayName = verified.DisplayName,
            Channel = verified.Channel,
            SessionReference = verified.SessionReference,
            CapabilityReference = verified.CapabilityReference,
            ApproverIsRequester = verified.ApproverIsRequester,
            PlanHash = proposal.SealedPlanHash!,
            InitiationDigest = ComputeInitiationDigest(proposal.Initiation!),
            BindingDigest = ComputeBindingDigest(proposal),
            ProposalVersion = proposal.Version,
            ApprovedAt = verified.ApprovedAt,
        };

    // A rejection only closes the proposal, so it needs no review capability, but it needs the same
    // verified person in an interactive browser session as an approval.
    public async Task VerifyRejectionAsync(OperationProposal proposal, HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(context);
        RefuseNonHumanTransport(context);
        // No capability is issued, so the binding digest is not needed and unsealed proposals can be rejected.
        var human = await LoadHumanAsync(context.Request.Cookies[AdminAuthSessionStore.AuthSessionCookieName],
            ProposalTarget(proposal, bindingDigest: string.Empty), context.RequestAborted).ConfigureAwait(false);
        if (CanonicalSecurityActor.Resolve(context.User)?.ActorId != human.ActorId)
            throw new HumanApprovalRequiredException();
    }

    private async Task<HumanApprovalGrant> OpenCapabilityAsync(HumanApprovalTarget target, HttpContext context)
    {
        if (!ReferenceEquals(context, requestContext.HttpContext)
            || context.GetEndpoint()?.Metadata.GetMetadata<AdminHumanApprovalEndpointMetadata>() != AdminHumanApprovalEndpointMetadata.Review
            || !HttpMethods.IsGet(context.Request.Method))
            throw new HumanApprovalRequiredException();
        RefuseNonHumanTransport(context);
        var tenant = ResolveRequestTenant(target, context);
        if (!string.Equals(target.TenantId, tenant, StringComparison.Ordinal))
            throw new HumanApprovalRequiredException();
        var human = await LoadHumanAsync(context.Request.Cookies[AdminAuthSessionStore.AuthSessionCookieName],
            target, context.RequestAborted).ConfigureAwait(false);
        if (CanonicalSecurityActor.Resolve(context.User)?.ActorId != human.ActorId)
            throw new HumanApprovalRequiredException();
        var now = timeProvider.GetUtcNow();
        var expiresAt = now + CapabilityLifetime;
        if (human.ExpiresAt < expiresAt) expiresAt = human.ExpiresAt;
        if (target.ExpiresAt is { } targetExpiry && targetExpiry < expiresAt) expiresAt = targetExpiry;
        if (expiresAt <= now) throw new HumanApprovalRequiredException();
        var capability = new OperationHumanApprovalCapability
        {
            Version = OperationHumanApprovalEvidence.CurrentVersion,
            Decision = "approve",
            Audience = ResolveAudience(),
            TargetKind = target.Kind,
            TargetId = target.Id,
            TargetVersion = target.Version,
            BindingDigest = target.BindingDigest,
            ActorId = human.ActorId,
            TenantId = target.TenantId,
            SessionReference = human.SessionReference,
            ClaimsDigest = human.ClaimsDigest,
            Nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            IssuedAt = now,
            ExpiresAt = expiresAt,
        };
        return new HumanApprovalGrant(expiresAt, _protector.Protect(JsonSerializer.Serialize(
            capability, OperationHumanApprovalJsonContext.Default.OperationHumanApprovalCapability)));
    }

    private async Task<VerifiedHumanDecision> VerifyCapabilityAsync(
        HumanApprovalTarget target, OperationProposalApprovalContext approval, CancellationToken cancellationToken)
    {
        var checkedCapability = await CheckCapabilityAsync(target, approval, cancellationToken).ConfigureAwait(false);
        var decision = checkedCapability.Decision;
        var replayLifetime = checkedCapability.ExpiresAt - decision.ApprovedAt + ReplayClockSkewBuffer;
        await ConsumeCapabilityNonceAsync(checkedCapability.Context,
            new TokenReplayRegistrationRequest("human-approval-cap:" + decision.CapabilityReference, target.Id, replayLifetime),
            cancellationToken).ConfigureAwait(false);
        return decision;
    }

    private async Task<VerifiedHumanDecision> PreviewCapabilityAsync(
        HumanApprovalTarget target, OperationProposalApprovalContext approval, CancellationToken cancellationToken)
    {
        var checkedCapability = await CheckCapabilityAsync(target, approval, cancellationToken).ConfigureAwait(false);
        if (checkedCapability.Context.RequestServices.GetService<ITokenReplayStore>() is null)
            throw new HumanApprovalRequiredException();
        return checkedCapability.Decision;
    }

    private async Task<CheckedCapability> CheckCapabilityAsync(
        HumanApprovalTarget target, OperationProposalApprovalContext approval, CancellationToken cancellationToken)
    {
        var context = requestContext.HttpContext ?? throw new HumanApprovalRequiredException();
        if (context.GetEndpoint()?.Metadata.GetMetadata<AdminHumanApprovalEndpointMetadata>() != AdminHumanApprovalEndpointMetadata.Approve
            || !HttpMethods.IsPost(context.Request.Method))
            throw new HumanApprovalRequiredException();
        RefuseNonHumanTransport(context);
        var tokens = context.Request.Headers[CapabilityHeader];
        if (tokens.Count != 1) throw new HumanApprovalRequiredException();
        var capability = ReadCapability(tokens[0]);
        var now = timeProvider.GetUtcNow();
        ValidateCapability(target, capability, new CapabilityValidationContext(context, approval.TenantId, now));
        var human = await LoadHumanAsync(context.Request.Cookies[AdminAuthSessionStore.AuthSessionCookieName],
            target, cancellationToken).ConfigureAwait(false);
        if (capability.ActorId != human.ActorId || capability.ActorId != approval.ApprovedBy
            || CanonicalSecurityActor.Resolve(context.User)?.ActorId != human.ActorId
            || capability.SessionReference != human.SessionReference || capability.ClaimsDigest != human.ClaimsDigest
            || capability.ExpiresAt > human.ExpiresAt
            || (target.ExpiresAt is { } targetExpiry && capability.ExpiresAt > targetExpiry))
            throw new HumanApprovalRequiredException();
        var approverIsRequester = ResolveApproverIsRequester(target.RequestedBy, human.ActorId);
        var capabilityReference = Hash(Encoding.UTF8.GetBytes(capability.Nonce));
        return new CheckedCapability(context, capability.ExpiresAt, new VerifiedHumanDecision
        {
            ActorId = human.ActorId,
            DisplayName = human.DisplayName,
            ApproverIsRequester = approverIsRequester,
            SessionReference = human.SessionReference,
            Channel = human.Channel,
            CapabilityReference = capabilityReference,
            ApprovedAt = now,
        });
    }

    private readonly record struct CheckedCapability(
        HttpContext Context, DateTimeOffset ExpiresAt, VerifiedHumanDecision Decision);

    private void ValidateCapability(
        HumanApprovalTarget target, OperationHumanApprovalCapability capability, CapabilityValidationContext validation)
    {
        if (capability.Version != OperationHumanApprovalEvidence.CurrentVersion
            || capability.Decision != "approve" || string.IsNullOrWhiteSpace(capability.Nonce)
            || capability.ExpiresAt <= validation.Now || capability.IssuedAt > validation.Now
            || capability.ExpiresAt - capability.IssuedAt > CapabilityLifetime
            || capability.Audience != ResolveAudience() || capability.TargetKind != target.Kind
            || capability.TargetId != target.Id || capability.TargetVersion != target.Version
            || capability.BindingDigest != target.BindingDigest || capability.TenantId != target.TenantId
            || capability.TenantId != ResolveApprovalTenant(target, validation.HttpContext, validation.ApprovalTenantId)
            || capability.TenantId != ResolveRequestTenant(target, validation.HttpContext))
            throw new HumanApprovalRequiredException();
    }

    private readonly record struct CapabilityValidationContext(HttpContext HttpContext, string? ApprovalTenantId, DateTimeOffset Now);

    private static async Task ConsumeCapabilityNonceAsync(
        HttpContext context, TokenReplayRegistrationRequest registration, CancellationToken cancellationToken)
    {
        var replayStore = context.RequestServices.GetService<ITokenReplayStore>()
            ?? throw new HumanApprovalRequiredException();
        TokenReplayRegistrationOutcome outcome;
        try
        {
            outcome = await replayStore.TryRegisterAsync(registration, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            throw new HumanApprovalRequiredException();
        }

        if (!outcome.Registered)
        {
            throw new HumanApprovalRequiredException();
        }
    }

    // Every refused direct deploy or release approval is audited like a refused proposal approval.
    private async Task<T> AuditWorkflowRefusalAsync<T>(
        WorkflowApprovalAttempt attempt, Func<Task<T>> verify, CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(attempt.Approval.ApprovedBy))
                throw new HumanApprovalRefusedException(OperationApprovalDenialReason.ActorIdentityMissing);
            return await verify().ConfigureAwait(false);
        }
        catch (HumanApprovalRequiredException exception)
        {
            await OperationApprovalDenialRecorder.RecordAsync(scopes, new()
            {
                Subject = OperationApprovalDenialSubject.For(attempt.Operation),
                Actor = string.IsNullOrWhiteSpace(attempt.Approval.ApprovedBy)
                    ? AuditEvent.AnonymousActor : attempt.Approval.ApprovedBy,
                Reason = OperationApprovalDenialRecorder.HumanApprovalReason(exception),
                Decision = OperationApprovalDecision.Approve,
            }, cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private bool ResolveApproverIsRequester(string? requestedBy, string approverActorId)
    {
        var approverIsRequester = IsSameActor(requestedBy, approverActorId);
        if (approverIsRequester && !IsSelfApprovalAllowed())
        {
            throw new SecondApproverRequiredException();
        }

        return approverIsRequester;
    }

    // The rule is one human yes, so a person may approve what they requested; two-person control is an operator opt-in.
    private bool IsSelfApprovalAllowed()
    {
        var configured = configuration[AllowSelfApprovalKey];
        return string.IsNullOrWhiteSpace(configured) || (bool.TryParse(configured, out var allowed) && allowed);
    }

    private static bool IsSameActor(string? requestedBy, string approverActorId)
    {
        if (string.IsNullOrWhiteSpace(requestedBy))
        {
            return false;
        }

        if (string.Equals(requestedBy, approverActorId, StringComparison.Ordinal))
        {
            return true;
        }

        var requestedKey = CanonicalSecurityActor.ResolveIdentityKey(requestedBy);
        var approverKey = CanonicalSecurityActor.ResolveIdentityKey(approverActorId);
        return requestedKey is not null && string.Equals(requestedKey, approverKey, StringComparison.Ordinal);
    }

    private static string? ResolveRequestTenant(HumanApprovalTarget target, HttpContext context)
    {
        var requestTenant = context.RequestServices.GetService<ITenantContext>();
        // A platform-owned workflow stays global when middleware supplied only the anonymous default.
        return target.TenantId is null && requestTenant?.Source == TenantContextSource.Default
            ? null : requestTenant?.TenantId;
    }

    private static string? ResolveApprovalTenant(HumanApprovalTarget target, HttpContext context, string? tenantId)
    {
        var requestTenant = context.RequestServices.GetService<ITenantContext>();
        return target.TenantId is null && requestTenant?.Source == TenantContextSource.Default && tenantId == requestTenant.TenantId
            ? null : string.IsNullOrEmpty(tenantId) ? null : tenantId;
    }

    private static HumanApprovalTarget ProposalTarget(OperationProposal proposal) =>
        ProposalTarget(proposal, ComputeBindingDigest(proposal));

    private static HumanApprovalTarget ProposalTarget(OperationProposal proposal, string bindingDigest)
    {
        var deadline = OperationProposalApprovalWindow.GetDeadline(proposal);
        var expiresAt = proposal.Evidence?.ExpiresAt is { } evidenceExpiry && evidenceExpiry < deadline
            ? evidenceExpiry
            : deadline;
        return new(
            "operation-proposal", proposal.ProposalId, proposal.Version, proposal.TenantId,
            bindingDigest, expiresAt,
            principal => OperationApprovalAuthorization.PermitsOperationScope(principal, proposal),
            proposal.RequestedBy);
    }

    public static void RefuseNonHumanTransport(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments("/mcp", StringComparison.OrdinalIgnoreCase)
            || RequestCredentialCatalog.HasExplicitCredential(context.Request)
            || string.IsNullOrEmpty(context.Request.Cookies[AdminAuthSessionStore.AuthSessionCookieName])
            || AdminSessionCrossSiteRequestGuard.IsCrossSiteUnsafeRequest(context.Request))
        {
            throw new HumanApprovalRequiredException();
        }
    }

    private async Task<VerifiedHumanSession> LoadHumanAsync(
        string? sessionId, HumanApprovalTarget target, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var session = await services.GetRequiredService<AdminAuthSessionStore>()
            .GetInteractiveSessionForApprovalAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null || session.Claims.Length == 0) throw new HumanApprovalRequiredException();

        services.GetService<RequestTenantContext>()?.Set(target.TenantId, TenantContextSource.Claim);
        var principal = AdminAuthClaimsProjector.CreatePrincipal(session.Claims, OidcAuthenticationExtensions.AdminSessionScheme,
            session.Origin == AdminAuthSessionOrigin.Builtin ? "admin" : "oidc");
        principal = await services.GetRequiredService<IClaimsTransformation>().TransformAsync(principal).ConfigureAwait(false);
        var actor = CanonicalSecurityActor.Resolve(principal);
        var authorization = new OperationApprovalAuthorization(
            services.GetRequiredService<IPermissionResolver>(), services.GetRequiredService<IAuthorizationService>());
        if (actor is not { IsDurablyRevalidatable: true }
            || !await authorization.CanDecideAsync(principal, cancellationToken).ConfigureAwait(false)
            || !target.PermitsScope(principal))
        {
            throw new HumanApprovalRequiredException();
        }

        return new VerifiedHumanSession
        {
            ActorId = actor.ActorId,
            DisplayName = PersonDisplayName(principal),
            SessionReference = Hash(Encoding.UTF8.GetBytes(sessionId!)),
            Channel = session.Origin == AdminAuthSessionOrigin.Builtin
                ? OperationHumanApprovalEvidence.InteractivePasswordChannel
                : OperationHumanApprovalEvidence.InteractiveOidcChannel,
            ClaimsDigest = Hash(JsonSerializer.SerializeToUtf8Bytes(session.Claims,
                AdminAuthSessionStoreJsonContext.Default.AdminAuthSessionClaimArray)),
            ExpiresAt = session.ExpiresAt,
        };
    }

    private static string? PersonDisplayName(ClaimsPrincipal principal)
        => new[] { ClaimTypes.Email, "email", "preferred_username", ClaimTypes.Name, "name" }
            .Select(type => principal.FindFirst(type)?.Value)
            .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));

    private static void ValidateBoundProposal(OperationProposal proposal)
    {
        if (proposal.Status != OperationProposalStatus.AwaitingApproval)
            throw new InvalidOperationException("The proposal is no longer awaiting human approval.");
        if (proposal.Initiation is not { Version: OperationInitiationEvidence.CurrentVersion } initiation)
            throw new InvalidOperationException("This proposal requires a fresh proposal with versioned initiation evidence before human approval.");
        if (proposal.SealedPlanHash != OperationApprovalPlanSeal.Compute(proposal.Plan)
            || initiation.PlanHash != proposal.SealedPlanHash
            || initiation.PrincipalId != proposal.RequestedBy
            || initiation.TenantId != proposal.TenantId
            || proposal.GuardrailDecision is null
            || initiation.PolicyRevision != OperationGateway.ComputePolicyRevision(proposal.GuardrailDecision))
        {
            throw new HumanApprovalRequiredException();
        }

        if (ProposalContentView.Of(proposal).Refusal is { } refusal)
            throw new ProposalNotShownInFullException(refusal);
    }

    private OperationHumanApprovalCapability ReadCapability(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > MaximumCapabilityLength) throw new HumanApprovalRequiredException();
        try
        {
            return JsonSerializer.Deserialize(_protector.Unprotect(token),
                OperationHumanApprovalJsonContext.Default.OperationHumanApprovalCapability)
                ?? throw new HumanApprovalRequiredException();
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or ArgumentException)
        {
            throw new HumanApprovalRequiredException();
        }
    }

    private string ResolveAudience() => BaseUrlResolver.TryGetConfiguredBaseUrl(configuration, out var audience)
        ? audience
        : throw new ServiceUnavailableException("Configure Public:BaseUrl to enable human approval.");

    internal static string ComputeBindingDigest(OperationProposal proposal) => Hash(JsonSerializer.SerializeToUtf8Bytes(
        OperationHumanApprovalBinding.From(proposal), OperationHumanApprovalJsonContext.Default.OperationHumanApprovalBinding));

    internal static string ComputeInitiationDigest(OperationInitiationEvidence initiation) => Hash(
        JsonSerializer.SerializeToUtf8Bytes(OperationInitiationEvidenceV1.From(initiation),
            OperationHumanApprovalJsonContext.Default.OperationInitiationEvidenceV1));

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed record HumanApprovalTarget(string Kind, string Id, long Version, string? TenantId,
        string BindingDigest, DateTimeOffset? ExpiresAt, Func<ClaimsPrincipal, bool> PermitsScope,
        string? RequestedBy = null);
    private sealed record WorkflowApprovalAttempt(WorkflowOperationRecord Operation, OperationProposalApprovalContext Approval);
    private sealed record HumanApprovalGrant(DateTimeOffset ExpiresAt, string Capability);
    private sealed record VerifiedHumanDecision
    {
        public required string ActorId { get; init; }
        public string? DisplayName { get; init; }
        public required bool ApproverIsRequester { get; init; }
        public required string SessionReference { get; init; }
        public required string Channel { get; init; }
        public required string CapabilityReference { get; init; }
        public required DateTimeOffset ApprovedAt { get; init; }
    }

    private sealed record VerifiedHumanSession
    {
        public required string ActorId { get; init; }
        public string? DisplayName { get; init; }
        public required string SessionReference { get; init; }
        public required string Channel { get; init; }
        public required string ClaimsDigest { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }
}

internal class HumanApprovalRequiredException(string message) : InvalidOperationException(message)
{
    public HumanApprovalRequiredException()
        : this("Human approval requires a live interactive browser session and a valid review capability. Open the proposal in Console; MCP tokens and API keys cannot approve it.")
    {
    }
}

internal sealed class HumanApprovalRefusedException(OperationApprovalDenialReason reason) : HumanApprovalRequiredException
{
    public OperationApprovalDenialReason Reason { get; } = reason;
}

internal sealed class ProposalNotShownInFullException(string refusal) : InvalidOperationException(refusal);

internal sealed class SecondApproverRequiredException() : HumanApprovalRequiredException(
    "This server requires a second person to approve changes: you requested this one, so another approver must approve it in Console.");
