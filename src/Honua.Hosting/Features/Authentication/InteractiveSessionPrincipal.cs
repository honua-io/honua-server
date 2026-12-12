// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace Honua.Infrastructure.Authentication;

internal static class InteractiveSessionPrincipal
{
    internal const string InteractiveProvenanceClaimType = "honua_interactive_provenance";
    private const string InteractiveProvenanceClaimValue = "true";

    private static readonly HashSet<string> HumanAuthenticationMethods = new(
        ["face", "fido", "fido2", "fingerprint", "iris", "mfa", "otp", "smartcard", "webauthn", "wia"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly string[] InteractiveAuthenticationSchemes =
    [
        JwtBearerDefaults.AuthenticationScheme,
        OidcAuthenticationExtensions.CompositeScheme,
        OidcAuthenticationExtensions.AdminSessionScheme,
        OidcAuthenticationExtensions.OidcScheme,
        OidcAuthenticationExtensions.GoogleScheme,
        OidcAuthenticationExtensions.OktaScheme,
        OidcAuthenticationExtensions.Auth0Scheme,
        OidcAuthenticationExtensions.AzureAdScheme,
    ];

    internal static bool IsInteractive(ClaimsPrincipal principal)
    {
        return !HasMachineGrant(principal) && principal.Identities.Any(identity =>
            identity.IsAuthenticated &&
            IsHumanSession(identity) &&
            (InteractiveAuthenticationSchemes.Any(scheme =>
                 string.Equals(identity.AuthenticationType, scheme, StringComparison.OrdinalIgnoreCase)) ||
             HasSessionProvenance(identity)));
    }

    internal static void ReplaceWithServerDerivedProvenance(
        ClaimsPrincipal principal,
        string? configuredUserIdClaimType = null)
    {
        RemoveExistingProvenanceClaims(principal);

        if (HasMachineGrant(principal) ||
            principal.Identity is not ClaimsIdentity bearerIdentity ||
            !HasHumanSessionEvidence(bearerIdentity, configuredUserIdClaimType))
        {
            return;
        }

        bearerIdentity.AddClaim(new Claim(
            InteractiveProvenanceClaimType,
            InteractiveProvenanceClaimValue));
    }

    internal static bool HasVerifiedHumanSessionEvidence(
        ClaimsIdentity identity,
        string configuredUserIdClaimType)
        => !HasMachineGrant(identity) && HasHumanSessionEvidence(identity, configuredUserIdClaimType);

    private static void RemoveExistingProvenanceClaims(ClaimsPrincipal principal)
    {
        foreach (var identity in principal.Identities.OfType<ClaimsIdentity>())
        {
            var existing = identity.Claims
                .Where(static claim => string.Equals(
                    claim.Type,
                    InteractiveProvenanceClaimType,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();
            foreach (var claim in existing)
            {
                identity.RemoveClaim(claim);
            }
        }
    }

    private static bool IsHumanSession(ClaimsIdentity identity)
    {
        if (string.Equals(identity.AuthenticationType, JwtBearerDefaults.AuthenticationScheme, StringComparison.OrdinalIgnoreCase))
        {
            return !HasMachineGrant(identity) && HasSessionProvenance(identity);
        }

        return true;
    }

    private static bool HasSessionProvenance(ClaimsIdentity identity)
        => identity.HasClaim(c =>
            string.Equals(c.Type, InteractiveProvenanceClaimType, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.Value, InteractiveProvenanceClaimValue, StringComparison.OrdinalIgnoreCase));

    private static bool HasHumanSessionEvidence(
        ClaimsIdentity identity,
        string? configuredUserIdClaimType)
    {
        var hasSubject = identity.Claims.Any(claim =>
            IsSubjectClaim(claim.Type, configuredUserIdClaimType) &&
            !string.IsNullOrWhiteSpace(claim.Value));
        if (!hasSubject)
        {
            return false;
        }

        if (identity.Claims.Any(claim =>
                string.Equals(claim.Type, "amr", StringComparison.OrdinalIgnoreCase) &&
                HumanAuthenticationMethods.Contains(claim.Value)))
        {
            return true;
        }

        var hasSessionId = identity.Claims.Any(claim =>
            string.Equals(claim.Type, "sid", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(claim.Value));
        var authenticationTime = identity.Claims.FirstOrDefault(claim =>
            string.Equals(claim.Type, "auth_time", StringComparison.OrdinalIgnoreCase))?.Value;
        return hasSessionId &&
            long.TryParse(authenticationTime, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
            parsed > 0;
    }

    private static bool IsSubjectClaim(string claimType, string? configuredUserIdClaimType)
        => (!string.IsNullOrWhiteSpace(configuredUserIdClaimType) &&
            string.Equals(claimType, configuredUserIdClaimType, StringComparison.OrdinalIgnoreCase)) ||
           string.Equals(claimType, ClaimTypes.NameIdentifier, StringComparison.OrdinalIgnoreCase) ||
           string.Equals(claimType, "sub", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(claimType, "oid", StringComparison.OrdinalIgnoreCase);

    private static bool HasMachineGrant(ClaimsPrincipal principal)
        => principal.Identities.OfType<ClaimsIdentity>().Any(HasMachineGrant);

    private static bool HasMachineGrant(ClaimsIdentity identity)
        => identity.HasClaim(c =>
            (string.Equals(c.Type, "grant_type", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(c.Value, "client_credentials", StringComparison.OrdinalIgnoreCase)) ||
            (string.Equals(c.Type, "gty", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(c.Value, "client-credentials", StringComparison.OrdinalIgnoreCase)) ||
            (string.Equals(c.Type, "idtyp", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(c.Value, "app", StringComparison.OrdinalIgnoreCase)) ||
            (string.Equals(c.Type, "client_credentials", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(c.Value, "true", StringComparison.OrdinalIgnoreCase)) ||
            (string.Equals(c.Type, "honua_auth_flow", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(c.Value, "client_credentials", StringComparison.OrdinalIgnoreCase)));
}
