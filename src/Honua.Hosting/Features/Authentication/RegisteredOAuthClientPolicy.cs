// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Authentication;

internal enum PortalOAuthClientRegistrationKind
{
    Unregistered = 0,
    Registered = 1,
}

internal enum PortalOAuthClientRejectionKind
{
    InactiveClient = 0,
    None = 1,
    RedirectUriMismatch = 2,
    UnauthorizedGrant = 3,
}

internal sealed class PortalOAuthClientCheckResult
{
    private PortalOAuthClientCheckResult(
        PortalOAuthClientRegistrationKind registration,
        PortalOAuthClientRejectionKind rejectionKind,
        string? errorCode,
        string? errorDescription)
    {
        Registration = registration;
        RejectionKind = rejectionKind;
        ErrorCode = errorCode;
        ErrorDescription = errorDescription;
    }

    public PortalOAuthClientRegistrationKind Registration { get; }

    public bool IsRegistered => Registration == PortalOAuthClientRegistrationKind.Registered;

    public PortalOAuthClientRejectionKind RejectionKind { get; }

    public string? ErrorCode { get; }

    public string? ErrorDescription { get; }

    public bool Succeeded => RejectionKind == PortalOAuthClientRejectionKind.None;

    public static PortalOAuthClientCheckResult Unregistered()
        => new(PortalOAuthClientRegistrationKind.Unregistered, PortalOAuthClientRejectionKind.None, null, null);

    public static PortalOAuthClientCheckResult Registered()
        => new(PortalOAuthClientRegistrationKind.Registered, PortalOAuthClientRejectionKind.None, null, null);

    public static PortalOAuthClientCheckResult Reject(
        PortalOAuthClientRejectionKind kind,
        string errorCode,
        string errorDescription)
        => new(PortalOAuthClientRegistrationKind.Registered, kind, errorCode, errorDescription);
}

internal static class RegisteredOAuthClientPolicy
{
    internal const string AuthorizationCodeGrant = "authorization_code";
    internal const string RefreshTokenGrant = "refresh_token";
    internal const string ClientCredentialsGrant = "client_credentials";

    public static bool IsActive(OAuthClientRecord client, DateTimeOffset now)
        => client.RevokedAt is null && (!client.ExpiresAt.HasValue || client.ExpiresAt.Value > now);

    public static bool IsGrantAllowed(OAuthClientRecord client, string grantType)
        => client.AllowedGrantTypes.Count == 0 ||
           client.AllowedGrantTypes.Contains(grantType, StringComparer.OrdinalIgnoreCase);

    public static bool IsRedirectUriAllowed(OAuthClientRecord client, string? redirectUri)
    {
        if (string.IsNullOrWhiteSpace(redirectUri) || client.RedirectUris.Count == 0)
        {
            return false;
        }

        foreach (var registered in client.RedirectUris)
        {
            if (string.Equals(registered, redirectUri, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static PortalOAuthClientCheckResult EvaluateAuthorize(
        OAuthClientRecord? client,
        string redirectUri,
        DateTimeOffset now)
    {
        var activeCheck = EvaluateActiveRegistration(client, PortalOAuthClientRegistrationKind.Unregistered, now);
        if (!activeCheck.Succeeded || client is null)
        {
            return activeCheck;
        }

        if (!IsRedirectUriAllowed(client, redirectUri))
        {
            return PortalOAuthClientCheckResult.Reject(
                PortalOAuthClientRejectionKind.RedirectUriMismatch,
                "invalid_request",
                "redirect_uri is not registered for this client.");
        }

        return EvaluateGrant(client, AuthorizationCodeGrant);
    }

    public static PortalOAuthClientCheckResult EvaluateCallback(
        OAuthClientRecord? client,
        PortalOAuthBrokerSession session,
        DateTimeOffset now)
    {
        var registration = session.IsRegisteredClient
            ? PortalOAuthClientRegistrationKind.Registered
            : PortalOAuthClientRegistrationKind.Unregistered;
        var activeCheck = EvaluateActiveRegistration(client, registration, now);
        if (!activeCheck.Succeeded || client is null)
        {
            return activeCheck;
        }

        return EvaluateAuthorize(client, session.RedirectUri, now);
    }

    public static PortalOAuthClientCheckResult EvaluateAuthorizationCodeExchange(
        OAuthClientRecord? client,
        PortalOAuthAuthorizationCode code,
        DateTimeOffset now)
    {
        var registration = code.IsRegisteredClient
            ? PortalOAuthClientRegistrationKind.Registered
            : PortalOAuthClientRegistrationKind.Unregistered;
        var activeCheck = EvaluateActiveRegistration(client, registration, now);
        if (!activeCheck.Succeeded || client is null)
        {
            return activeCheck;
        }

        var grantCheck = EvaluateGrant(client, AuthorizationCodeGrant);
        if (!grantCheck.Succeeded)
        {
            return grantCheck;
        }

        return IsRedirectUriAllowed(client, code.RedirectUri)
            ? PortalOAuthClientCheckResult.Registered()
            : PortalOAuthClientCheckResult.Reject(
                PortalOAuthClientRejectionKind.RedirectUriMismatch,
                "invalid_grant",
                "redirect_uri is not registered for this client.");
    }

    public static PortalOAuthClientCheckResult EvaluateRefreshExchange(
        OAuthClientRecord? client,
        PortalOAuthRefreshToken token,
        DateTimeOffset now)
    {
        var registration = token.IsRegisteredClient
            ? PortalOAuthClientRegistrationKind.Registered
            : PortalOAuthClientRegistrationKind.Unregistered;
        var activeCheck = EvaluateActiveRegistration(client, registration, now);
        if (!activeCheck.Succeeded || client is null)
        {
            return activeCheck;
        }

        return EvaluateGrant(client, RefreshTokenGrant);
    }

    private static PortalOAuthClientCheckResult EvaluateActiveRegistration(
        OAuthClientRecord? client,
        PortalOAuthClientRegistrationKind previousRegistration,
        DateTimeOffset now)
    {
        if (client is null)
        {
            return previousRegistration == PortalOAuthClientRegistrationKind.Registered
                ? PortalOAuthClientCheckResult.Reject(
                    PortalOAuthClientRejectionKind.InactiveClient,
                    "invalid_client",
                    "OAuth client is no longer registered.")
                : PortalOAuthClientCheckResult.Unregistered();
        }

        if (!IsActive(client, now))
        {
            return PortalOAuthClientCheckResult.Reject(
                PortalOAuthClientRejectionKind.InactiveClient,
                "invalid_client",
                "OAuth client is expired or revoked.");
        }

        return PortalOAuthClientCheckResult.Registered();
    }

    private static PortalOAuthClientCheckResult EvaluateGrant(OAuthClientRecord client, string grantType)
        => IsGrantAllowed(client, grantType)
            ? PortalOAuthClientCheckResult.Registered()
            : PortalOAuthClientCheckResult.Reject(
                PortalOAuthClientRejectionKind.UnauthorizedGrant,
                "unauthorized_client",
                $"This client is not authorized to use the {grantType} grant.");
}
