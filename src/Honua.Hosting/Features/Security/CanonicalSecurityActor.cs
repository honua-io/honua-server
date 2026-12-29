// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Infrastructure.Authentication;

namespace Honua.Infrastructure.Security;

// A display name is never an identifier.
internal static class CanonicalSecurityActor
{
    private const string ApiKeyIdClaim = "api_key_id";
    private const string IssuerClaim = "iss";
    private const string SubjectClaim = "sub";
    internal const string EffectiveTenantClaim = "honua:effective_tenant";
    internal const string ScopeCeilingClaim = "honua:scope_ceiling";
    internal const string CanonicalActorClaim = "honua:canonical_actor";
    internal const string AuthenticationSchemeClaim = "honua:auth_scheme";
    internal const string FrameworkOwnedClaimProperty = "honua:framework_owned";

    // Per-issuance token metadata: lifetime, token id, authentication instant, hash
    // bindings, and provider-specific per-token identifiers (Entra ID uti/aio/rh). None
    // of these grants authority, and every one changes when a client refreshes a token.
    private static readonly HashSet<string> IssuanceClaimTypes = new(StringComparer.Ordinal)
    {
        "exp", "iat", "nbf", "jti", "auth_time", ClaimTypes.AuthenticationInstant,
        "at_hash", "c_hash", "nonce", "uti", "aio", "rh",
    };

    // Claim types the server's OWN authentication handlers mint and shared authorization
    // then reads as authoritative: the admin permission grammar, the credential-kind
    // discriminator, the API-key identity used for audit/partitioning, the rate-limit
    // tier, and the portal-token client binding. Nothing outside the process may supply
    // them, so an externally issued identity carries them only when this process stamped
    // them. Claim type lookup on ClaimsIdentity is case-insensitive, so the set is too.
    private static readonly HashSet<string> FrameworkAuthorityClaimTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "permission", "auth_type", "api_key_id", "api_key_name", "plan", "honua_plan",
        "portal_token_binding",
    };

    internal static bool IsFrameworkAuthorityClaimType(string? claimType)
        => claimType is not null && FrameworkAuthorityClaimTypes.Contains(claimType);

    // True when RemoveUnstampedAuthorityClaims would remove a claim from this identity.
    internal static bool HasUnstampedAuthorityClaim(ClaimsIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        foreach (var claim in identity.Claims)
        {
            if (FrameworkAuthorityClaimTypes.Contains(claim.Type) && !IsFrameworkOwnedClaim(claim))
            {
                return true;
            }
        }

        return false;
    }

    // An authority claim that arrived in an external token is removed; a claim minted in this process and stamped with provenance is kept.
    internal static bool RemoveUnstampedAuthorityClaims(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);

        var removedAny = false;
        foreach (var identity in principal.Identities)
        {
            List<Claim>? toRemove = null;
            foreach (var claim in identity.Claims)
            {
                if (FrameworkAuthorityClaimTypes.Contains(claim.Type) && !IsFrameworkOwnedClaim(claim))
                {
                    (toRemove ??= []).Add(claim);
                }
            }

            if (toRemove is null)
            {
                continue;
            }

            removedAny = true;
            foreach (var claim in toRemove)
            {
                identity.TryRemoveClaim(claim);
            }
        }

        return removedAny;
    }

    // Stamp provenance only when the values come from a server-side credential record, never from a caller-supplied token, assertion, or header.
    internal static void StampAuthorityClaims(ClaimsIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        foreach (var claim in identity.Claims.Where(static claim =>
                     FrameworkAuthorityClaimTypes.Contains(claim.Type)))
        {
            claim.Properties[FrameworkOwnedClaimProperty] = bool.TrueString;
        }
    }

    internal static Claim CreateStampedClaim(string type, string value)
    {
        var claim = new Claim(type, value);
        claim.Properties[FrameworkOwnedClaimProperty] = bool.TrueString;
        return claim;
    }

    public static bool IsActor(ClaimsPrincipal? principal, string? actorId)
        => !string.IsNullOrWhiteSpace(actorId)
            && string.Equals(actorId, Resolve(principal)?.ActorId, StringComparison.Ordinal);

    public static CanonicalSecurityActorIdentity? Resolve(ClaimsPrincipal? principal)
    {
        if (principal?.Identity is not ClaimsIdentity { IsAuthenticated: true } identity)
        {
            return null;
        }

        var scheme = NormalizeScheme(FindStampedValue(principal, AuthenticationSchemeClaim))
            ?? NormalizeScheme(identity.AuthenticationType);
        if (scheme is null)
        {
            return null;
        }

        if (string.Equals(scheme, AuthenticationExtensions.ApiKeyScheme, StringComparison.OrdinalIgnoreCase))
        {
            var apiKeyValue = identity.FindFirst(ApiKeyIdClaim)?.Value;
            if (!Guid.TryParse(apiKeyValue, out var apiKeyId))
            {
                return null;
            }

            return new CanonicalSecurityActorIdentity(
                $"{scheme}:api-key:{apiKeyId:D}", scheme, null, null, apiKeyId.ToString("D"), true);
        }

        var subject = NormalizeValue(identity.FindFirst(ClaimTypes.NameIdentifier)?.Value)
            ?? NormalizeValue(identity.FindFirst(SubjectClaim)?.Value);
        if (subject is not null)
        {
            var isOperatorBearer = string.Equals(
                scheme,
                OidcAuthenticationExtensions.OperatorBearerScheme,
                StringComparison.OrdinalIgnoreCase);
            var stampedSubjectIssuer = isOperatorBearer
                ? NormalizeValue(FindStampedValue(principal, OwnerIdentityScope.SubjectIssuerClaim))
                : null;
            var validatedIssuer = stampedSubjectIssuer ?? NormalizeValue(identity.FindFirst(IssuerClaim)?.Value);
            var issuer = isOperatorBearer ? stampedSubjectIssuer : validatedIssuer;
            return new CanonicalSecurityActorIdentity(
                $"{scheme}:subject:{Encode(issuer ?? "-")}:{Encode(subject)}",
                scheme, subject, validatedIssuer, null, true);
        }

        var name = NormalizeValue(identity.Name);
        return name is null
            ? null
            : new CanonicalSecurityActorIdentity(
                $"{scheme}:name:{Encode(name)}", scheme, null, null, null, false);
    }

    // Normalizes scheme-prefixed subject actor IDs ("{scheme}:subject:{iss}:{sub}") and
    // tenant-scoped caller IDs ("subject:{iss}:{sub}@tenant:{t}") to a scheme-independent key
    // ("subject:{iss}:{sub}") so separation-of-duties checks recognize the same person across channels.
    internal static string? ResolveIdentityKey(string? actorId)
    {
        var normalized = NormalizeValue(actorId);
        if (normalized is null)
        {
            return null;
        }

        var tenantSuffixIndex = normalized.IndexOf("@tenant:", StringComparison.Ordinal);
        if (tenantSuffixIndex >= 0)
        {
            normalized = normalized[..tenantSuffixIndex];
        }

        string rest;
        if (normalized.StartsWith("subject:", StringComparison.OrdinalIgnoreCase))
        {
            rest = normalized["subject:".Length..];
        }
        else
        {
            var subjectMarkerIndex = normalized.IndexOf(":subject:", StringComparison.OrdinalIgnoreCase);
            if (subjectMarkerIndex <= 0)
            {
                return null;
            }

            rest = normalized[(subjectMarkerIndex + ":subject:".Length)..];
        }

        var separatorIndex = rest.IndexOf(':');
        if (separatorIndex <= 0 || separatorIndex >= rest.Length - 1 || rest.IndexOf(':', separatorIndex + 1) >= 0)
        {
            return null;
        }

        return $"subject:{rest}";
    }

    internal static string BuildBindingKey(
        CanonicalSecurityActorIdentity actor,
        string? effectiveTenant,
        ClaimsPrincipal principal,
        string? authorityFingerprint)
    {
        var normalizedTenant = NormalizeValue(effectiveTenant);
        var tenant = normalizedTenant is null ? "none" : $"value:{normalizedTenant}";
        var scopeCeiling = ResolveScopeCeiling(principal);
        var authority = NormalizeValue(authorityFingerprint) ?? "not-bearer";
        return $"{actor.ActorId}:tenant:{Encode(tenant)}:scope:{Encode(scopeCeiling)}:authority:{Encode(authority)}";
    }

    // Issuance-only claims and request-binding projections are excluded so a refresh with the same authority keeps the same fingerprint.
    internal static string ResolveAuthorityFingerprint(ClaimsPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var claims = principal.Claims
            .Where(static claim => !IsRequestBindingProjection(claim) && !IssuanceClaimTypes.Contains(claim.Type))
            .Select(static claim => (claim.Type, claim.Value, claim.Issuer))
            .Order();
        var canonical = new System.Text.StringBuilder();
        foreach (var (type, value, issuer) in claims)
        {
            // Length-prefix every component so no delimiter inside a claim can make two
            // different claim sets serialize identically.
            canonical.Append(type.Length).Append(':').Append(type)
                .Append(value.Length).Append(':').Append(value)
                .Append(issuer.Length).Append(':').Append(issuer);
        }

        var digest = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(canonical.ToString()));
        return $"sha256:{Convert.ToHexStringLower(digest)}";
    }

    internal static bool IsRequestBindingProjection(Claim claim) =>
        IsFrameworkOwnedClaim(claim)
        && (claim.Type is CanonicalActorClaim or EffectiveTenantClaim or ScopeCeilingClaim
            or AuthenticationSchemeClaim or "honua:issuer" or OwnerIdentityScope.OwnerClaim
            or AgentPrincipal.RouteStampedAgentClaimType
            || (claim.Type == ClaimTypes.Role && claim.Value == AgentApprovalRule.AgentRole));

    internal static string ResolveScopeCeiling(ClaimsPrincipal principal)
    {
        if (!OperatorScopeCatalog.IsScopeGoverned(principal))
        {
            return "not-governed";
        }

        var scopes = OperatorScopeCatalog.CollectRecognizedScopes(principal)
            .OrderBy(static value => value, StringComparer.Ordinal)
            .ToArray();
        return scopes.Length == 0 ? "governed:none" : $"governed:set:{string.Join(' ', scopes)}";
    }

    internal static void StampRequestBinding(ClaimsPrincipal principal, string? effectiveTenant)
    {
        var actor = Resolve(principal);
        if (actor is null || principal.Identity is not ClaimsIdentity identity)
        {
            return;
        }

        Replace(identity, CanonicalActorClaim, actor.ActorId);
        Replace(identity, AuthenticationSchemeClaim, actor.AuthenticationScheme);
        Replace(identity, "honua:issuer", actor.SubjectIssuer);
        Replace(identity, EffectiveTenantClaim, NormalizeValue(effectiveTenant));
        Replace(identity, ScopeCeilingClaim, ResolveScopeCeiling(principal));
    }

    // A request-binding value is read only when it carries in-memory provenance an external token cannot supply.
    internal static string? FindStampedValue(ClaimsPrincipal principal, string claimType) =>
        principal.FindAll(claimType)
            .FirstOrDefault(IsFrameworkOwnedClaim)?.Value;

    internal static bool IsFrameworkOwnedClaim(Claim claim) =>
        claim.Properties.TryGetValue(FrameworkOwnedClaimProperty, out var value)
        && string.Equals(value, bool.TrueString, StringComparison.OrdinalIgnoreCase);

    internal static void StampFrameworkClaim(ClaimsIdentity identity, string type, string? value) =>
        Replace(identity, type, value);

    // Whether the principal came from a framework bearer handler is not decided from issuer-supplied claims.
    internal static bool IsBearerPrincipal(ClaimsPrincipal? principal) =>
        principal is not null
        && principal.Identities.Any(static identity => identity.IsAuthenticated)
        && (IsBearerScheme(FindStampedValue(principal, AuthenticationSchemeClaim))
            || principal.Identities.Any(static identity =>
                identity.IsAuthenticated && IsBearerScheme(identity.AuthenticationType)));

    internal static bool IsOperatorBearerOnlyPrincipal(ClaimsPrincipal principal)
    {
        var authenticated = principal.Identities.Where(static identity => identity.IsAuthenticated).ToArray();
        return authenticated.Length > 0
            && authenticated.All(static identity => string.Equals(identity.AuthenticationType?.Trim(),
                OidcAuthenticationExtensions.OperatorBearerScheme, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsBearerScheme(string? scheme) =>
        string.Equals(scheme?.Trim(), OidcAuthenticationExtensions.JwtBearerScheme, StringComparison.OrdinalIgnoreCase)
        || string.Equals(scheme?.Trim(), OidcAuthenticationExtensions.OperatorBearerScheme, StringComparison.OrdinalIgnoreCase);

    private static void Replace(ClaimsIdentity identity, string type, string? value)
    {
        var hasValue = !string.IsNullOrWhiteSpace(value);
        if (hasValue && HoldsOnlyStampedValue(identity, type, value!))
        {
            return;
        }

        RemoveAllOfType(identity, type);
        if (hasValue)
        {
            var claim = new Claim(type, value!);
            claim.Properties[FrameworkOwnedClaimProperty] = bool.TrueString;
            identity.AddClaim(claim);
        }
    }

    // A re-stamp with the value already stamped keeps the existing claim instead of re-creating it.
    private static bool HoldsOnlyStampedValue(ClaimsIdentity identity, string type, string value)
    {
        Claim? match = null;
        foreach (var claim in identity.Claims)
        {
            if (!string.Equals(claim.Type, type, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (match is not null)
            {
                return false;
            }

            match = claim;
        }

        // Keep only the exact-case claim a re-stamp would create; any variant is re-created as before.
        return match is not null
            && string.Equals(match.Type, type, StringComparison.Ordinal)
            && IsFrameworkOwnedClaim(match)
            && string.Equals(match.Value, value, StringComparison.Ordinal);
    }

    private static void RemoveAllOfType(ClaimsIdentity identity, string type)
    {
        List<Claim>? matches = null;
        foreach (var claim in identity.Claims)
        {
            if (string.Equals(claim.Type, type, StringComparison.OrdinalIgnoreCase))
            {
                (matches ??= []).Add(claim);
            }
        }

        if (matches is null)
        {
            return;
        }

        foreach (var claim in matches)
        {
            identity.RemoveClaim(claim);
        }
    }

    private static string Encode(string value) => Uri.EscapeDataString(value);

    private static string? NormalizeScheme(string? value)
    {
        var normalized = value?.Trim();
        return string.IsNullOrEmpty(normalized) ? null : normalized.ToLowerInvariant();
    }

    private static string? NormalizeValue(string? value)
    {
        var normalized = value?.Trim();
        return string.IsNullOrEmpty(normalized) ? null : normalized;
    }
}

internal sealed record CanonicalSecurityActorIdentity(
    string ActorId,
    string AuthenticationScheme,
    string? SubjectId,
    string? SubjectIssuer,
    string? ApiKeyId,
    bool IsDurablyRevalidatable);
