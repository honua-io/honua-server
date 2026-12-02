// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Authentication;

internal static partial class OidcAuthenticationLog
{
    [LoggerMessage(
        EventId = 4201,
        Level = LogLevel.Warning,
        Message = "JWT token validation failed: {ErrorMessage}")]
    public static partial void JwtAuthenticationFailed(ILogger logger, string errorMessage);

    [LoggerMessage(
        EventId = 4202,
        Level = LogLevel.Debug,
        Message = "JWT token validated")]
    public static partial void JwtTokenValidated(ILogger logger);

    [LoggerMessage(
        EventId = 4203,
        Level = LogLevel.Warning,
        Message = "OIDC authentication failed for scheme {Scheme}: {ErrorMessage}")]
    public static partial void OidcAuthenticationFailed(ILogger logger, string scheme, string errorMessage);

    [LoggerMessage(
        EventId = 4204,
        Level = LogLevel.Debug,
        Message = "OIDC token validated for scheme {Scheme}")]
    public static partial void OidcTokenValidated(ILogger logger, string scheme);

    [LoggerMessage(
        EventId = 4205,
        Level = LogLevel.Debug,
        Message = "Claims transformed: {ClaimCount} claims added")]
    public static partial void ClaimsTransformed(ILogger logger, int claimCount);

    [LoggerMessage(
        EventId = 4209,
        Level = LogLevel.Information,
        Message = "OIDC configuration loaded: AzureAD={AzureAdEnabled}, Google={GoogleEnabled}, Generic={GenericEnabled}, Okta={OktaEnabled}, Auth0={Auth0Enabled}")]
    public static partial void OidcConfigurationLoaded(ILogger logger, bool azureAdEnabled, bool googleEnabled, bool genericEnabled, bool oktaEnabled, bool auth0Enabled);

    [LoggerMessage(
        EventId = 4211,
        Level = LogLevel.Warning,
        Message = "OIDC token replay detected")]
    public static partial void TokenReplayDetected(ILogger logger);

    [LoggerMessage(
        EventId = 4213,
        Level = LogLevel.Warning,
        Message = "OIDC token replay protection could not reach the replay store.")]
    public static partial void TokenReplayStoreAccessFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 4214,
        Level = LogLevel.Warning,
        Message = "OIDC token replay protection is enabled but no replay store is registered.")]
    public static partial void TokenReplayCacheUnavailable(ILogger logger);

    [LoggerMessage(
        EventId = 4215,
        Level = LogLevel.Information,
        Message = "Portal named-user credential rejected by OIDC verifier: {Reason}")]
    public static partial void PortalCredentialRejected(ILogger logger, string reason);

    [LoggerMessage(
        EventId = 4216,
        Level = LogLevel.Warning,
        Message = "OIDC discovery metadata unavailable for portal credential verification: {Reason}")]
    public static partial void PortalCredentialMetadataUnavailable(ILogger logger, string reason);

    [LoggerMessage(
        EventId = 4217,
        Level = LogLevel.Warning,
        Message = "OIDC token rejected: replay protection cache is unavailable and ReplayProtectionFailClosed is enabled.")]
    public static partial void TokenReplayProtectionUnavailableFailClosed(ILogger logger);

    [LoggerMessage(
        EventId = 4218,
        Level = LogLevel.Debug,
        Message = "OIDC custom claims mapping is configured but the identity.claims-mapping entitlement is not active; applying default claims normalization only.")]
    public static partial void CustomClaimsMappingNotEntitled(ILogger logger);

    [LoggerMessage(
        EventId = 4221,
        Level = LogLevel.Debug,
        Message = "OIDC role claim types are configured but the identity.oidc entitlement is not active; reading roles from the default claim types only.")]
    public static partial void RoleClaimSelectionNotEntitled(ILogger logger);

    [LoggerMessage(
        EventId = 4219,
        Level = LogLevel.Debug,
        Message = "OIDC token reuse admitted as a continuation of the server-issued session it is bound to.")]
    public static partial void TokenReplayContinuationAccepted(ILogger logger);

    [LoggerMessage(
        EventId = 4220,
        Level = LogLevel.Warning,
        Message = "OIDC token replay continuation could not be recorded in the replay store; reuse of this token will be rejected as a replay.")]
    public static partial void TokenReplayContinuationBindFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 4222,
        Level = LogLevel.Warning,
        Message = "OIDC callback for scheme {Scheme} refused: {ErrorMessage}")]
    public static partial void OidcRemoteCallbackRefused(ILogger logger, string scheme, string errorMessage);

    [LoggerMessage(
        EventId = 4223,
        Level = LogLevel.Information,
        Message = "Triggering on-demand JWKS refresh for OIDC issuer {Issuer} after encountering unknown signing key id {KeyId}")]
    public static partial void JwksRefreshTriggeredForUnknownKid(ILogger logger, string issuer, string keyId);

    [LoggerMessage(
        EventId = 4224,
        Level = LogLevel.Information,
        Message = "Completed on-demand JWKS refresh for OIDC issuer {Issuer}: {KeyCount} signing key(s) loaded")]
    public static partial void JwksRefreshSucceededForUnknownKid(ILogger logger, string issuer, int keyCount);

    [LoggerMessage(
        EventId = 4225,
        Level = LogLevel.Warning,
        Message = "Throttled on-demand JWKS refresh for OIDC issuer {Issuer}: cooldown active ({RetryAfterSeconds:F1}s remaining)")]
    public static partial void JwksRefreshThrottledForUnknownKid(ILogger logger, string issuer, double retryAfterSeconds);

    [LoggerMessage(
        EventId = 4226,
        Level = LogLevel.Warning,
        Message = "On-demand JWKS refresh failed for OIDC issuer {Issuer}")]
    public static partial void JwksRefreshFailedForUnknownKid(ILogger logger, string issuer, Exception exception);

}
