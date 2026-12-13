// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Encodings.Web;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Infrastructure.Stac;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Infrastructure.Authentication;

// A query-string API key is accepted where a portal token is, but a key with any administrative authority is refused on that transport because the URL is retained by clients and proxies.
internal sealed class PortalTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IPortalTokenIssuer tokenIssuer) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    internal const string TokenQueryParameter = "token";
    internal const string BearerPrefix = "Bearer ";
    internal const string GeoServicesAuthorizationHeader = "X-Esri-Authorization";

    private const string InvalidTokenMessage = "The supplied portal token is invalid, expired, or bound to a different client.";
    private const string SourceRefusedMessage = "Too many failed authentication attempts from this source.";
    private const int PortalTokenLength = 64;

    private readonly IPortalTokenIssuer _tokenIssuer = tokenIssuer ?? throw new ArgumentNullException(nameof(tokenIssuer));

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Beside a credential that already authenticated, only the GeoServices header is judged, so its refusal is not
        // masked; it never replaces that identity or its live-stream credential.
        var besideAnotherCredential = Context.User.Identity?.IsAuthenticated == true;
        var (token, hasConflictingValues, transport) = besideAnotherCredential
            ? ReadGeoServicesHeader()
            : await ReadSoleCredentialTokenAsync().ConfigureAwait(false);
        var fromQuery = transport == PortalTokenTransport.Query;
        if (hasConflictingValues)
        {
            // Two different values leave no single credential to judge; one of them may be a refused key.
            ApiKeyAuthenticationFailure.MarkRefusedCredential(Context);
            return AuthenticateResult.Fail("Conflicting portal token values were supplied.");
        }

        if (string.IsNullOrEmpty(token))
        {
            return AuthenticateResult.NoResult();
        }

        var binding = new PortalTokenBinding(
            Referer: Request.Headers.Referer.FirstOrDefault(),
            ClientIp: Context.Connection.RemoteIpAddress?.ToString());

        var validation = await _tokenIssuer.ValidateAsync(token, binding, Context.RequestAborted).ConfigureAwait(false);
        if (validation is not null)
        {
            if (!besideAnotherCredential)
            {
                MarkQueryCredential(fromQuery);
                AdmitIssuedTokenToLiveStreams(token, validation);
            }

            return AuthenticateResult.Success(new AuthenticationTicket(validation.Principal, Scheme.Name));
        }

        // An unknown or expired issued token is never an API key, so it neither reaches the key check nor counts as a failed attempt.
        if (HasIssuedTokenShape(token))
        {
            MarkRejectedCredential(token, transport);
            return AuthenticateResult.Fail(InvalidTokenMessage);
        }

        var apiKey = await TryAuthenticateApiKeyAsync(token).ConfigureAwait(false);
        if (apiKey.Rejection == ApiKeyRejection.SourceRefused)
        {
            MarkRejectedCredential(token, transport);
            return AuthenticateResult.Fail(SourceRefusedMessage);
        }

        if (apiKey.Success?.Principal is { } apiKeyPrincipal)
        {
            if (fromQuery && HasAdministrativeAuthority(apiKeyPrincipal))
            {
                // Admin keys must never travel in a URL; require a header transport.
                PortalTokenLog.QueryStringAdminApiKeyRefused(Logger);
                ApiKeyAuthenticationFailure.MarkRefusedCredential(Context);
                return AuthenticateResult.Fail(
                    "API keys with administrative authority must not be sent in the token query parameter; use the X-API-Key header.");
            }

            MarkQueryCredential(fromQuery);
            return AuthenticateResult.Success(new AuthenticationTicket(apiKeyPrincipal, apiKey.Success!.Properties!, Scheme.Name));
        }

        MarkRejectedCredential(token, transport);
        return AuthenticateResult.Fail(InvalidTokenMessage);
    }

    // A token from any transport must match a GeoServices header value sent with it.
    private async ValueTask<(string? Token, bool HasConflictingValues, PortalTokenTransport Transport)> ReadSoleCredentialTokenAsync()
    {
        var (token, hasConflictingValues, transport) = await ExtractTokenAsync().ConfigureAwait(false);
        hasConflictingValues |= transport != PortalTokenTransport.GeoServicesHeader && DiffersFromGeoServicesHeader(token);
        return (token, hasConflictingValues, transport);
    }

    private void AdmitIssuedTokenToLiveStreams(string token, PortalTokenValidation validation)
    {
        Context.Features.Set(LiveStreamCredentialFeature.ForSecret("PortalToken", token, validation.ExpiresAt) with
        {
            BackingCredential = validation.SourceApiKeyId is { } keyId ? new("AdminApiKey", keyId.ToString("D")) : null
        });
    }

    // A rejected value shaped like a managed API key, or any value in the dedicated GeoServices credential header,
    // is a refused credential on every route, never an anonymous request.
    private void MarkRejectedCredential(string token, PortalTokenTransport transport)
    {
        if (transport == PortalTokenTransport.GeoServicesHeader || InMemoryAdminApiKeyStore.HasManagedKeyShape(token))
        {
            ApiKeyAuthenticationFailure.MarkRefusedCredential(Context);
        }
    }

    // A credential that arrived in the request URI is recorded so the response can be marked private.
    private void MarkQueryCredential(bool fromQuery)
    {
        if (fromQuery)
        {
            Context.Items[PortalTokenAuthenticationExtensions.QueryCredentialKey] = true;
        }
    }

    private static bool HasAdministrativeAuthority(ClaimsPrincipal principal)
        => principal.IsInRole("admin") ||
           principal.IsInRole(AdminApiKeyPermission.ScopedAdminRole) ||
           principal.IsInRole(AdminApiKeyPermission.ApprovedOperationRole) ||
           principal.FindAll(AdminApiKeyPermission.PermissionClaimType)
               .Any(claim => AdminApiKeyPermission.IsAdministrativeGrant(claim.Value));

    // Portal tokens are 64 lowercase hex characters and OIDC access tokens are JWTs; managed keys carry their own prefix.
    private static bool HasIssuedTokenShape(string token)
        => (token.Length == PortalTokenLength && token.All(char.IsAsciiHexDigitLower))
           || (token.StartsWith("eyJ", StringComparison.Ordinal) && token.Count(character => character == '.') == 2);

    private async Task<ApiKeyValidation> TryAuthenticateApiKeyAsync(string token)
    {
        // Hosts that do not register API-key authentication have no key to match.
        var dependencies = Context.RequestServices.GetService<ApiKeyAuthenticationDependencies>();
        if (dependencies is null)
        {
            return new ApiKeyValidation(null, ApiKeyRejection.InvalidKey);
        }

        // Validate under the API-key scheme so the principal is indistinguishable from an
        // X-API-Key one: tenant binding, audit actor type and authorization all key off it.
        // The request context carries Origin/Referer and the resolved client IP, so a key's
        // referrer and IP restrictions apply on every token transport, the URL included.
        var apiKey = await ApiKeyAuthenticationHandler.ValidateApiKeyAsync(
            new ApiKeyPresentation(token, AuthenticationExtensions.ApiKeyScheme, ApiKeyRequestContext.From(Context)),
            dependencies,
            Logger,
            Context.RequestAborted).ConfigureAwait(false);
        return apiKey;
    }

    private async ValueTask<(string? Token, bool HasConflictingValues, PortalTokenTransport Transport)> ExtractTokenAsync()
    {
        if (Request.Query.TryGetValue(TokenQueryParameter, out var queryToken) &&
            !StringValues.IsNullOrEmpty(queryToken) &&
            !IsStacPaginationCursor(queryToken))
        {
            var extracted = ReadRepeatedToken(queryToken);
            if (extracted.HasConflictingValues || extracted.Token is not null)
            {
                return (extracted.Token, extracted.HasConflictingValues, PortalTokenTransport.Query);
            }
        }

        var fromGeoServicesHeader = ReadGeoServicesHeader();
        if (fromGeoServicesHeader.HasConflictingValues || fromGeoServicesHeader.Token is not null)
        {
            return fromGeoServicesHeader;
        }

        if (Request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            var fromAuthorization = TryReadBearerHeader(authHeader);
            if (!string.IsNullOrEmpty(fromAuthorization))
            {
                return (fromAuthorization, false, PortalTokenTransport.Authorization);
            }
        }

        var fromForm = await TryReadFormTokenAsync().ConfigureAwait(false);
        return (fromForm.Token, fromForm.HasConflictingValues, PortalTokenTransport.Form);
    }

    // A token read from another transport cannot stand in for a different value in the GeoServices header.
    private bool DiffersFromGeoServicesHeader(string? token)
    {
        var header = ReadGeoServicesHeader();
        return header.HasConflictingValues ||
            (header.Token is not null && !string.Equals(header.Token, token, StringComparison.Ordinal));
    }

    // Every bearer value in the header is read, so a refused value cannot hide behind an earlier valid one.
    private (string? Token, bool HasConflictingValues, PortalTokenTransport Transport) ReadGeoServicesHeader()
    {
        string? token = null;
        foreach (var value in Request.Headers[GeoServicesAuthorizationHeader])
        {
            if (string.IsNullOrWhiteSpace(value) || !value.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var candidate = value[BearerPrefix.Length..].Trim();
            if (candidate.Length == 0)
            {
                continue;
            }

            if (token is not null && !string.Equals(token, candidate, StringComparison.Ordinal))
            {
                return (null, true, PortalTokenTransport.GeoServicesHeader);
            }

            token = candidate;
        }

        return (token, false, PortalTokenTransport.GeoServicesHeader);
    }

    private bool IsStacPaginationCursor(StringValues queryToken)
    {
        // Only /stac treats offset:N as a continuation cursor. A real portal token
        // in the query string still wins, including on /stac.
        if (queryToken.Count != 1 ||
            !Request.Path.StartsWithSegments("/stac", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return StacContinuationTokens.IsCursor(queryToken[0]);
    }

    private async ValueTask<(string? Token, bool HasConflictingValues)> TryReadFormTokenAsync()
    {
        // Form tokens are a GSR POST transport. Do not parse multipart or
        // arbitrary request bodies as credentials: those surfaces have their own
        // validation and must not gain an implicit authentication path.
        if (!HasFormUrlEncodedContentType(Request))
        {
            return default;
        }

        Request.EnableBuffering();
        try
        {
            var form = await Request.ReadFormAsync(Context.RequestAborted).ConfigureAwait(false);
            if (!form.TryGetValue(TokenQueryParameter, out var formToken) || StringValues.IsNullOrEmpty(formToken))
            {
                return default;
            }

            return ReadRepeatedToken(formToken);
        }
        catch (InvalidDataException)
        {
            // A malformed form is not a credential. Let the endpoint retain its
            // normal request-validation behavior rather than failing auth parsing.
            return default;
        }
        finally
        {
            // Preserve the raw body for downstream endpoint handlers as well as
            // Request.Form's cached collection.
            if (Request.Body.CanSeek)
            {
                Request.Body.Position = 0;
            }
        }
    }

    private static (string? Token, bool HasConflictingValues) ReadRepeatedToken(StringValues values)
    {
        // Native GSR SOAP clients can repeat the same token. StringValues.ToString
        // joins duplicates with commas and can discard empty values; inspect each
        // supplied value so conflicts cannot select an identity or fall back.
        var candidate = values[0]?.Trim();
        for (var index = 1; index < values.Count; index++)
        {
            if (!string.Equals(candidate, values[index]?.Trim(), StringComparison.Ordinal))
            {
                return (null, true);
            }
        }

        return (string.IsNullOrWhiteSpace(candidate) ? null : candidate, false);
    }

    internal static bool HasFormUrlEncodedContentType(HttpRequest request)
    {
        var contentType = request.ContentType;
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        var separator = contentType.IndexOf(';');
        var mediaType = (separator >= 0 ? contentType[..separator] : contentType).Trim();
        return string.Equals(mediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryReadBearerHeader(StringValues headerValues)
    {
        foreach (var value in headerValues)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (value.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var candidate = value[BearerPrefix.Length..].Trim();
                if (!string.IsNullOrEmpty(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}

internal enum PortalTokenTransport
{
    Query,
    GeoServicesHeader,
    Authorization,
    Form,
}
