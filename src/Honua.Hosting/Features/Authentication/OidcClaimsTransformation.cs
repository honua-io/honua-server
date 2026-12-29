// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication;

// Role claim selection needs identity.oidc; custom mappings and tenant mapping need identity.claims-mapping. Either is skipped, and is not an authentication failure, when its entitlement is inactive.
internal sealed class OidcClaimsTransformation(
    IOptions<OidcAuthenticationOptions> oidcOptions,
    ILogger<OidcClaimsTransformation> logger,
    IServiceProvider serviceProvider,
    IPrincipalMembershipSource? membershipSource = null) : IClaimsTransformation
{
    private readonly OidcAuthenticationOptions _options = oidcOptions.Value;

    internal const string RolesFromClaimsMappingClaimType = "honua_roles_from_claims_mapping";

    internal const string RoleClaimSelectionProvenance = "role-claim-selection";

    internal const string CustomMappingProvenance = "custom-mapping";

    internal const string RolesWithoutClaimsMappingClaimType = "honua_roles_without_claims_mapping";

    internal const string TenantFromClaimsMappingClaimType = "honua_tenant_from_claims_mapping";

    // These tenant claim types stay aligned with the portal credential verifier.
    private static readonly string[] TenantClaimTypes = ["tenant_id", "tid"];

    private static readonly HashSet<string> ReservedProvenanceClaimTypes =
    [
        RolesFromClaimsMappingClaimType,
        RolesWithoutClaimsMappingClaimType,
        TenantFromClaimsMappingClaimType,
    ];

    // An issuer or a custom mapping must not populate framework-owned authorization provenance.
    internal static bool IsReservedProvenanceClaimType(string? claimType)
        => claimType is not null
           && (ReservedProvenanceClaimTypes.Contains(claimType)
               || CanonicalSecurityActor.IsFrameworkAuthorityClaimType(claimType));

    public async Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity is not ClaimsIdentity identity || !identity.IsAuthenticated)
        {
            return principal;
        }

        // The `honua:` namespace carries framework-owned request-binding state.
        // Remove issuer-supplied copies across every identity before any audit or
        // durable capture can consume them. A safely re-entered transformation
        // preserves only claims carrying in-memory framework provenance.
        RemoveUntrustedFrameworkClaims(principal);

        // Strip framework provenance before retaining provider values for configured
        // mappings. A claim such as `permission` can be a legitimate mapping SOURCE
        // without being allowed to authorize a request under its original claim type.
        RemoveReservedProvenanceClaims(principal);

        // The snapshot keeps provider authority claims readable as mapping sources after the
        // strip below. Without custom mappings and with nothing to strip, the live identity reads
        // the same claims before AddClaims, so the per-request clone is skipped.
        var needsPreStripClone = _options.ClaimsMapping.CustomMappings.Count > 0
            || CanonicalSecurityActor.HasUnstampedAuthorityClaim(identity);
        var mappingSource = needsPreStripClone ? identity.Clone() : identity;

        // The admin permission grammar, the credential-kind discriminator, the API-key
        // identity and the rate-limit tier are minted by this process's own authentication
        // handlers and read as authoritative by shared authorization. Every handler that
        // mints them stamps in-memory framework provenance, so dropping the unstamped
        // copies here leaves an externally issued identity with exactly the authority its
        // roles confer. This runs BEFORE the auth_type branch below, so an issuer cannot
        // choose the transformation path either. Configured role mapping is unaffected:
        // it targets role claim types, which are not in this set.
        CanonicalSecurityActor.RemoveUnstampedAuthorityClaims(principal);

        // Skip transformation for API key authenticated users (including
        // layer-scoped write keys and frozen job capabilities, which must not be
        // granted default roles or the owner's current, broader role membership).
        var authType = identity.FindFirst("auth_type")?.Value;
        if (authType is "admin" or "dev-bypass" or LayerScopedWriteKey.AuthType or ScopedJobTokenIssuer.AuthTypeClaimValue)
        {
            serviceProvider.GetService<OwnerIdentityScope>()?.StampOwner(principal, mappingSource);
            return principal;
        }

        var roleClaimSelectionEntitled = IsRoleClaimSelectionEntitled();
        var claimsMappingEntitled = IsCustomMappingEntitled();

        var transformedClaims = new List<Claim>();

        // Normalize user ID claim
        var userId = FindClaimValue(mappingSource,
            _options.ClaimsMapping.UserIdClaimType,
            ClaimTypes.NameIdentifier,
            "sub",
            "oid");

        if (!string.IsNullOrEmpty(userId) && !identity.HasClaim(c => c.Type == ClaimTypes.NameIdentifier))
        {
            transformedClaims.Add(new Claim(ClaimTypes.NameIdentifier, userId));
        }

        // Normalize name claim
        var name = FindClaimValue(mappingSource,
            _options.ClaimsMapping.NameClaimType,
            ClaimTypes.Name,
            "name",
            "preferred_username",
            "email",
            ClaimTypes.Email,
            "cognito:username",
            "given_name");

        if (!string.IsNullOrEmpty(name) && !identity.HasClaim(c => c.Type == ClaimTypes.Name))
        {
            transformedClaims.Add(new Claim(ClaimTypes.Name, name));
        }

        // Normalize email claim
        var email = FindClaimValue(mappingSource,
            _options.ClaimsMapping.EmailClaimType,
            ClaimTypes.Email,
            "email",
            "upn");

        if (!string.IsNullOrEmpty(email) && !identity.HasClaim(c => c.Type == ClaimTypes.Email))
        {
            transformedClaims.Add(new Claim(ClaimTypes.Email, email));
        }

        // Map roles from provider-specific claims
        var rolesWithoutMapping = GetRoleClaims(identity, roleClaimSelectionEntitled: false);
        var roles = GetRoleClaims(mappingSource, roleClaimSelectionEntitled);
        var fallbackRoles = BuildEffectiveRoles(identity, rolesWithoutMapping);
        var fullRoles = BuildEffectiveRoles(identity, roles);
        var customMappingAddsRole = false;

        // A CustomMappings entry targeting ClaimTypes.Role runs after the gathered-role and
        // admin passes below. Include any value it will actually emit in the full persisted set
        // without changing the existing transformation order.
        if (claimsMappingEntitled && !identity.HasClaim(claim => claim.Type == ClaimTypes.Role))
        {
            // codeql[cs/linq/missed-select]: adds a mapped role only when that role is not already present
            foreach (var mapping in _options.ClaimsMapping.CustomMappings.Where(
                         static mapping => string.Equals(
                             mapping.Value, ClaimTypes.Role, StringComparison.Ordinal)))
            {
                var sourceValue = mappingSource.FindFirst(mapping.Key)?.Value;
                if (!string.IsNullOrEmpty(sourceValue) &&
                    !fullRoles.Contains(sourceValue, StringComparer.OrdinalIgnoreCase))
                {
                    fullRoles.Add(sourceValue);
                    customMappingAddsRole = true;
                }
            }
        }

        // Provenance for anything that PERSISTS these roles. A portal token exchange copies the
        // transformed ClaimTypes.Role values into a durable record, and restoring them later
        // re-admits roles the live gate would now refuse — including a synthesized `admin` —
        // because the restore path never re-runs this transformation. Marking the principal
        // lets the exchange record that its roles depend on the entitlement, so the restore can
        // revalidate instead of trusting them forever.
        // A CustomMappings entry can target ClaimTypes.Role directly, which emits a role LATER
        // in this method — after GetRoleClaims has already run — so counting gathered roles
        // alone missed it and the principal went unmarked. The portal exchange then persisted
        // that custom role as entitlement-independent and it kept authorizing requests after
        // identity.claims-mapping expired.
        // The absence check MUST mirror the mapping loop below, which skips a mapping whose
        // target claim type is already present. Without it, an identity that already carries a
        // directly-issued role plus a configured `x -> ClaimTypes.Role` mapping was marked
        // mapping-derived even though the loop emitted nothing - so an expired entitlement
        // stripped a legitimate role that direct OIDC authentication keeps.
        var rolesDependOnClaimsMapping = (roleClaimSelectionEntitled || claimsMappingEntitled)
            && !new HashSet<string>(fullRoles, StringComparer.OrdinalIgnoreCase)
                .SetEquals(fallbackRoles);

        // The restore revalidates against identity.oidc only when no custom mapping contributed
        // a role; a role set a custom mapping touched needs identity.claims-mapping as a whole.
        var rolesProvenance = customMappingAddsRole ? CustomMappingProvenance : RoleClaimSelectionProvenance;

        // Roles are not the only authorization claim a CustomMappings entry can synthesize.
        // A mapping may target `tenant_id` (or the Azure `tid` the verifier falls back to),
        // which the portal exchange persists and TenantContextMiddleware later uses to select
        // the tenant scope. Marking only role provenance meant an expired entitlement dropped
        // the mapping-derived roles while the mapping-derived TENANT kept authorizing
        // cross-tenant access indefinitely.
        var mappedTenantClaimType = ResolveMappedTenantClaimType(mappingSource, claimsMappingEntitled);
        foreach (var role in roles.Where(role => !identity.HasClaim(c => c.Type == ClaimTypes.Role && c.Value == role)))
        {
            transformedClaims.Add(new Claim(ClaimTypes.Role, role));
        }

        // Add default role if no roles found
        if (roles.Count == 0 && !identity.HasClaim(c => c.Type == ClaimTypes.Role))
        {
            transformedClaims.Add(new Claim(ClaimTypes.Role, _options.DefaultRole));
        }

        // Check if user should have admin role based on provider roles
        var hasAdminRole = _options.AdminRoles.Any(adminRole =>
            roles.Contains(adminRole, StringComparer.OrdinalIgnoreCase));

        if (hasAdminRole && !identity.HasClaim(c => c.Type == ClaimTypes.Role && c.Value == "admin"))
        {
            transformedClaims.Add(new Claim(ClaimTypes.Role, "admin"));
        }

        if (mappedTenantClaimType is not null &&
            !identity.HasClaim(c => c.Type == TenantFromClaimsMappingClaimType))
        {
            transformedClaims.Add(new Claim(TenantFromClaimsMappingClaimType, mappedTenantClaimType));
        }

        if (rolesDependOnClaimsMapping && !identity.HasClaim(c => c.Type == RolesFromClaimsMappingClaimType))
        {
            transformedClaims.Add(new Claim(RolesFromClaimsMappingClaimType, rolesProvenance));
            transformedClaims.AddRange(fallbackRoles
                .Where(role => !identity.HasClaim(
                    claim => claim.Type == RolesWithoutClaimsMappingClaimType &&
                        string.Equals(claim.Value, role, StringComparison.OrdinalIgnoreCase)))
                .Select(role => new Claim(RolesWithoutClaimsMappingClaimType, role)));
        }

        // Add auth_type claim if not present. The value is derived from the scheme ASP.NET
        // selected, never from the token, so it is stamped as framework-owned and survives
        // a re-entered transformation.
        if (!identity.HasClaim(c => c.Type == "auth_type"))
        {
            var scheme = identity.AuthenticationType ?? "oidc";
            transformedClaims.Add(CanonicalSecurityActor.CreateStampedClaim("auth_type", scheme));
        }

        // Apply custom mappings (Enterprise identity.claims-mapping only)
        if (claimsMappingEntitled)
        {
            foreach (var mapping in _options.ClaimsMapping.CustomMappings)
            {
                // Validation rejects this configuration for operator feedback, but keep the
                // application path fail-closed too. Tests and custom IOptions providers can
                // bypass validation, and allowing a mapping to recreate these markers after
                // RemoveReservedProvenanceClaims ran would let provider-controlled values choose
                // the fallback roles/tenant persisted in a portal token.
                if (IsReservedProvenanceClaimType(mapping.Value))
                {
                    continue;
                }

                var sourceValue = mappingSource.FindFirst(mapping.Key)?.Value;
                if (!string.IsNullOrEmpty(sourceValue) && !identity.HasClaim(c => c.Type == mapping.Value))
                {
                    transformedClaims.Add(new Claim(mapping.Value, sourceValue));
                }
            }
        }

        // Add transformed claims to identity
        if (transformedClaims.Count > 0)
        {
            identity.AddClaims(transformedClaims);
            OidcAuthenticationLog.ClaimsTransformed(logger, transformedClaims.Count);
        }

        // The owner value is derived after the user id claim is normalized and from the issuer's own claims, never from a custom mapping.
        serviceProvider.GetService<OwnerIdentityScope>()?.StampOwner(principal, mappingSource);

        // All mapped and synthesized roles use ClaimTypes.Role. Make role checks
        // read those normalized claims, including when the handler uses the default
        // "roles" claim type and only AdditionalRoleClaimTypes is configured.
        // Gathering above retains the live entitlement checks.
        ClaimsPrincipal result = principal;
        if (!string.Equals(identity.RoleClaimType, ClaimTypes.Role, StringComparison.Ordinal))
        {
            var normalized = new ClaimsIdentity(
                identity, null, identity.AuthenticationType, identity.NameClaimType, ClaimTypes.Role);
            result = new ClaimsPrincipal(principal.Identities.Select(candidate =>
                ReferenceEquals(candidate, identity) ? normalized : candidate));
        }

        var effectiveRoleClaimType = serviceProvider.GetService<IOptions<RbacOptions>>()?.Value.EffectiveRoleClaimType;
        var revalidated = await ManagedMembershipRevalidation
            .ApplyAsync(result, (membershipSource, effectiveRoleClaimType))
            .ConfigureAwait(false);

        if (revalidated.Identity?.IsAuthenticated == true
            && AgentPrincipal.HasAgentCredentialBinding(revalidated, _options))
        {
            AgentPrincipal.MarkAgent(revalidated);
        }

        return revalidated;
    }

    private bool HasCustomRoleClaimType()
        => !string.Equals(
            _options.ClaimsMapping.RoleClaimType,
            ClaimsMappingOptions.DefaultRoleClaimType,
            StringComparison.OrdinalIgnoreCase);

    // Choosing which claims carry roles (RoleClaimType, AdditionalRoleClaimTypes) belongs to
    // single-provider OIDC (identity.oidc, Pro), so Okta `groups` and Auth0 namespaced role
    // claims work without identity.claims-mapping. Below Pro the selection is skipped and only
    // the default role claim types are read, so an unentitled deployment cannot point
    // RoleClaimType at `groups` and have raw provider group values read as roles and match
    // AdminRoles.
    private bool IsRoleClaimSelectionEntitled()
    {
        var configured = HasCustomRoleClaimType() || _options.ClaimsMapping.AdditionalRoleClaimTypes.Length > 0;
        var entitled = !configured
            || LicenseGate.IsEntitlementActive(serviceProvider, FeatureCatalog.OidcAuthenticationKey);
        if (!entitled)
        {
            OidcAuthenticationLog.RoleClaimSelectionNotEntitled(logger);
        }

        return entitled;
    }

    // Arbitrary CustomMappings, including a mapped tenant, are Enterprise
    // (identity.claims-mapping). When configured but unentitled they are skipped while
    // default claims normalization continues to run.
    private bool IsCustomMappingEntitled()
    {
        var entitled = _options.ClaimsMapping.CustomMappings.Count == 0
            || LicenseGate.IsEntitlementActive(serviceProvider, FeatureCatalog.OidcClaimsMappingKey);
        if (!entitled)
        {
            OidcAuthenticationLog.CustomClaimsMappingNotEntitled(logger);
        }

        return entitled;
    }

    private static string? FindClaimValue(ClaimsIdentity identity, params string[] claimTypes)
    {
        return claimTypes
            .Select(identity.FindFirst)
            .FirstOrDefault(claim => claim != null && !string.IsNullOrEmpty(claim.Value))
            ?.Value;
    }

    private static void RemoveReservedProvenanceClaims(ClaimsPrincipal principal)
    {
        foreach (var claimsIdentity in principal.Identities)
        {
            List<Claim>? toRemove = null;
            foreach (var claim in claimsIdentity.Claims)
            {
                if (ReservedProvenanceClaimTypes.Contains(claim.Type))
                {
                    (toRemove ??= []).Add(claim);
                }
            }

            if (toRemove is null)
            {
                continue;
            }

            foreach (var claim in toRemove)
            {
                claimsIdentity.TryRemoveClaim(claim);
            }
        }
    }

    private static void RemoveUntrustedFrameworkClaims(ClaimsPrincipal principal)
    {
        foreach (var claimsIdentity in principal.Identities)
        {
            List<Claim>? toRemove = null;
            foreach (var claim in claimsIdentity.Claims)
            {
                if (claim.Type.StartsWith("honua:", StringComparison.OrdinalIgnoreCase)
                    && !CanonicalSecurityActor.IsFrameworkOwnedClaim(claim))
                {
                    (toRemove ??= []).Add(claim);
                }
            }

            if (toRemove is null)
            {
                continue;
            }

            foreach (var claim in toRemove)
            {
                claimsIdentity.TryRemoveClaim(claim);
            }
        }
    }

    private List<string> GetRoleClaims(ClaimsIdentity identity, bool roleClaimSelectionEntitled)
    {
        var roles = new List<string>();

        // Check standard role claims
        roles.AddRange(identity.FindAll(ClaimTypes.Role).Select(c => c.Value));

        // Check Azure AD specific role claims (hardcoded for backward compatibility). This is
        // the ungated default and stays available to every edition.
        roles.AddRange(identity.FindAll(ClaimsMappingOptions.DefaultRoleClaimType).Select(c => c.Value));

        // JsonWebTokenHandler mapped the singular JWT `role` claim into ClaimTypes.Role before
        // inbound mapping was disabled. Preserve that compatibility explicitly alongside the
        // existing plural `roles` normalization.
        roles.AddRange(identity.FindAll("role").Select(c => c.Value));

        // The configured primary and additional role claim types (e.g. Okta "groups", Auth0
        // "{namespace}/roles") are honoured only under identity.oidc.
        if (roleClaimSelectionEntitled)
        {
            roles.AddRange(identity.FindAll(_options.ClaimsMapping.RoleClaimType).Select(c => c.Value));
            foreach (var claimType in _options.ClaimsMapping.AdditionalRoleClaimTypes)
            {
                roles.AddRange(identity.FindAll(claimType).Select(c => c.Value));
            }
        }

        return roles.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private List<string> BuildEffectiveRoles(ClaimsIdentity identity, List<string> gatheredRoles)
    {
        var effectiveRoles = new List<string>(gatheredRoles);
        if (effectiveRoles.Count == 0 && !identity.HasClaim(claim => claim.Type == ClaimTypes.Role))
        {
            effectiveRoles.Add(_options.DefaultRole);
        }

        var hasAdminRole = _options.AdminRoles.Any(adminRole =>
            effectiveRoles.Contains(adminRole, StringComparer.OrdinalIgnoreCase));
        if (hasAdminRole &&
            !identity.HasClaim(claim =>
                claim.Type == ClaimTypes.Role &&
                string.Equals(claim.Value, "admin", StringComparison.OrdinalIgnoreCase)) &&
            !effectiveRoles.Contains("admin", StringComparer.OrdinalIgnoreCase))
        {
            effectiveRoles.Add("admin");
        }

        return effectiveRoles;
    }

    private string? ResolveMappedTenantClaimType(
        ClaimsIdentity identity,
        bool claimsMappingEntitled)
    {
        if (!claimsMappingEntitled)
        {
            return null;
        }

        // The verifier selects tenant_id before tid. Stop at the first claim type that will be
        // present after this transformation and report provenance only when that winning claim
        // is emitted by a custom mapping. A mapped fallback must not taint a higher-precedence
        // tenant issued directly by the provider.
        foreach (var claimType in TenantClaimTypes)
        {
            if (identity.HasClaim(claim => claim.Type == claimType))
            {
                return null;
            }

            var mappingEmitsClaim = _options.ClaimsMapping.CustomMappings.Any(mapping =>
                string.Equals(mapping.Value, claimType, StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(identity.FindFirst(mapping.Key)?.Value));
            if (mappingEmitsClaim)
            {
                return claimType;
            }
        }

        return null;
    }
}
