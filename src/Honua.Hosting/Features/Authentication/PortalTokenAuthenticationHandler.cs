// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Encodings.Web;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Stac;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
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
    private const int FormTokenBufferThresholdBytes = 32 * 1024;

    private readonly IPortalTokenIssuer _tokenIssuer = tokenIssuer ?? throw new ArgumentNullException(nameof(tokenIssuer));
    private bool _formTokenSearchStoppedBeforeEnd;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Beside a credential that already authenticated, judge the GeoServices header and any unjudged Bearer header
        // so a refused credential is never masked; it never replaces that identity or its live-stream credential.
        var besideAnotherCredential = Context.User.Identity?.IsAuthenticated == true;
        var (token, hasConflictingValues, hasMalformedHeader, transport) = besideAnotherCredential
            ? ReadHeadersBesideAnotherCredential()
            : await ReadSoleCredentialTokenAsync().ConfigureAwait(false);
        var fromQuery = transport == PortalTokenTransport.Query;
        if (hasMalformedHeader)
        {
            MarkHeaderParsingFailure(transport);
            return AuthenticateResult.Fail(transport == PortalTokenTransport.Authorization
                ? "Malformed Authorization Bearer header."
                : "Malformed X-Esri-Authorization header.");
        }

        if (hasConflictingValues)
        {
            return RefuseConflictingTokens(transport);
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
            if (await RestOfFormCarriesAnotherTokenAsync().ConfigureAwait(false))
            {
                return RefuseConflictingTokens(transport);
            }

            if (!besideAnotherCredential)
            {
                if (transport == PortalTokenTransport.Authorization)
                {
                    ApiKeyAuthenticationFailure.ClearBearerFailure(Context);
                }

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
            if (await RestOfFormCarriesAnotherTokenAsync().ConfigureAwait(false))
            {
                return RefuseConflictingTokens(transport);
            }

            if (fromQuery && HasAdministrativeAuthority(apiKeyPrincipal))
            {
                // Admin keys must never travel in a URL; require a header transport.
                PortalTokenLog.QueryStringAdminApiKeyRefused(Logger);
                ApiKeyAuthenticationFailure.MarkRefusedCredential(Context);
                return AuthenticateResult.Fail(
                    "API keys with administrative authority must not be sent in the token query parameter; use the X-API-Key header.");
            }

            if (!besideAnotherCredential && transport == PortalTokenTransport.Authorization)
            {
                ApiKeyAuthenticationFailure.ClearBearerFailure(Context);
            }

            MarkQueryCredential(fromQuery);
            return AuthenticateResult.Success(new AuthenticationTicket(apiKeyPrincipal, apiKey.Success!.Properties!, Scheme.Name));
        }

        MarkRejectedCredential(token, transport);
        return AuthenticateResult.Fail(InvalidTokenMessage);
    }

    // Two different values leave no single credential to judge; one of them may be a refused key.
    private AuthenticateResult RefuseConflictingTokens(PortalTokenTransport transport)
    {
        MarkHeaderParsingFailure(transport);
        return AuthenticateResult.Fail("Conflicting portal token values were supplied.");
    }

    private void MarkHeaderParsingFailure(PortalTokenTransport transport)
    {
        if (transport == PortalTokenTransport.Authorization)
        {
            if (!ApiKeyAuthenticationFailure.IsEndpointOwnedBearerPath(Request.Path))
            {
                ApiKeyAuthenticationFailure.MarkRefusedBearerCredential(Context);
            }

            return;
        }

        ApiKeyAuthenticationFailure.MarkRefusedCredential(Context);
    }

    // A token from any transport must match a GeoServices header value sent with it.
    private async ValueTask<(string? Token, bool HasConflictingValues, bool HasMalformedHeader, PortalTokenTransport Transport)> ReadSoleCredentialTokenAsync()
    {
        var (token, hasConflictingValues, hasMalformedHeader, transport) = await ExtractTokenAsync().ConfigureAwait(false);
        if (transport != PortalTokenTransport.GeoServicesHeader)
        {
            var geoServicesHeader = ReadGeoServicesHeader();
            hasMalformedHeader |= geoServicesHeader.HasMalformedHeader;
            hasConflictingValues |= geoServicesHeader.HasConflictingValues ||
                (geoServicesHeader.Token is not null && !string.Equals(geoServicesHeader.Token, token, StringComparison.Ordinal));
        }

        return (token, hasConflictingValues, hasMalformedHeader, transport);
    }

    private void AdmitIssuedTokenToLiveStreams(string token, PortalTokenValidation validation)
    {
        Context.Features.Set(LiveStreamCredentialFeature.ForSecret("PortalToken", validation.TokenReference ?? token, validation.ExpiresAt) with
        {
            BackingCredential = validation.SourceApiKeyId is { } keyId ? new("AdminApiKey", keyId.ToString("D")) : null
        });
    }

    // A rejected value shaped like a managed API key, an issued portal/bearer token, or any value
    // in the dedicated GeoServices credential header is a refused credential, never an anonymous request.
    private void MarkRejectedCredential(string token, PortalTokenTransport transport)
    {
        if (transport == PortalTokenTransport.GeoServicesHeader || InMemoryAdminApiKeyStore.HasManagedKeyShape(token))
        {
            ApiKeyAuthenticationFailure.MarkRefusedCredential(Context);
            return;
        }

        if (ApiKeyAuthenticationFailure.IsEndpointOwnedBearerPath(Request.Path))
        {
            return;
        }

        if (HasPortalTokenShape(token)
            || HasJwtShape(token)
            || transport == PortalTokenTransport.Authorization)
        {
            ApiKeyAuthenticationFailure.MarkRefusedBearerCredential(Context);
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
        => HasPortalTokenShape(token) || HasJwtShape(token);

    private static bool HasPortalTokenShape(string token)
        => token.Length == PortalTokenLength && token.All(char.IsAsciiHexDigitLower);

    private static bool HasJwtShape(string token)
        => token.StartsWith("eyJ", StringComparison.Ordinal) && token.Count(character => character == '.') == 2;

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

    private async ValueTask<(string? Token, bool HasConflictingValues, bool HasMalformedHeader, PortalTokenTransport Transport)> ExtractTokenAsync()
    {
        if (Request.Query.TryGetValue(TokenQueryParameter, out var queryToken) &&
            !StringValues.IsNullOrEmpty(queryToken) &&
            !IsStacPaginationCursor(queryToken))
        {
            var extracted = ReadRepeatedToken(queryToken);
            if (extracted.HasConflictingValues || extracted.Token is not null)
            {
                return (extracted.Token, extracted.HasConflictingValues, false, PortalTokenTransport.Query);
            }
        }

        var fromGeoServicesHeader = ReadGeoServicesHeader();
        if (fromGeoServicesHeader.HasMalformedHeader || fromGeoServicesHeader.HasConflictingValues || fromGeoServicesHeader.Token is not null)
        {
            return fromGeoServicesHeader;
        }

        var fromAuthorization = ReadAuthorizationBearerHeader();
        if (fromAuthorization.HasMalformedHeader || fromAuthorization.HasConflictingValues || fromAuthorization.Token is not null)
        {
            return fromAuthorization;
        }

        var fromForm = await TryReadFormTokenAsync().ConfigureAwait(false);
        if (fromForm.Token is not null)
        {
            Context.Features.Set(new PresentedFormToken(fromForm.Token));
        }

        return (fromForm.Token, fromForm.HasConflictingValues, false, PortalTokenTransport.Form);
    }

    // Every value in the dedicated GeoServices credential header is judged: blank, non-Bearer, or
    // empty-Bearer values fail closed and cannot hide behind another valid credential.
    private (string? Token, bool HasConflictingValues, bool HasMalformedHeader, PortalTokenTransport Transport) ReadGeoServicesHeader()
    {
        if (!Request.Headers.TryGetValue(GeoServicesAuthorizationHeader, out var values))
        {
            return (null, false, false, PortalTokenTransport.GeoServicesHeader);
        }

        if (values.Count == 0)
        {
            return (null, false, true, PortalTokenTransport.GeoServicesHeader);
        }

        string? token = null;
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value) || !value.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return (null, false, true, PortalTokenTransport.GeoServicesHeader);
            }

            var candidate = value[BearerPrefix.Length..].Trim();
            if (candidate.Length == 0)
            {
                return (null, false, true, PortalTokenTransport.GeoServicesHeader);
            }

            if (token is not null && !string.Equals(token, candidate, StringComparison.Ordinal))
            {
                return (null, true, false, PortalTokenTransport.GeoServicesHeader);
            }

            token = candidate;
        }

        return (token, false, false, PortalTokenTransport.GeoServicesHeader);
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
        if (!CanReadFormToken())
        {
            return default;
        }

        try
        {
            var formToken = await ReadFormTokenValuesAsync().ConfigureAwait(false);
            return StringValues.IsNullOrEmpty(formToken) ? default : ReadRepeatedToken(formToken);
        }
        catch (IOException) when (!Context.RequestAborted.IsCancellationRequested)
        {
            return default;
        }
        finally
        {
            if (Request.Body.CanSeek)
            {
                Request.Body.Position = 0;
            }
        }
    }

    private bool CanReadFormToken()
    {
        if (!LimitsEnforcementMiddleware.HasRequestBody(Context)
            || !HasFormUrlEncodedContentType(Request)
            || Request.ContentLength > ResolveMaxBodyBytes()
            || !IsFormTokenPath(Request.Path))
        {
            return false;
        }

        var endpointFeature = Context.Features.Get<IEndpointFeature>();
        if (endpointFeature is not null && endpointFeature.Endpoint is null)
        {
            return false;
        }

        var endpoint = endpointFeature?.Endpoint;
        return endpoint is null
               || endpoint.Metadata.GetMetadata<IAuthorizeData>() is null
               || endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
    }

    private static bool IsFormTokenPath(PathString path)
        => path.StartsWithSegments("/rest/services", StringComparison.OrdinalIgnoreCase)
           || path.StartsWithSegments("/services", StringComparison.OrdinalIgnoreCase)
           || path.StartsWithSegments("/sharing", StringComparison.OrdinalIgnoreCase)
           || path.StartsWithSegments("/portal", StringComparison.OrdinalIgnoreCase);

    private LimitsOptions Limits => Context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value;

    private long ResolveMaxBodyBytes()
        => LimitsEnforcementMiddleware.ResolveMaxPayloadSize(Context, Limits);

    private async Task<StringValues> ReadFormTokenValuesAsync()
    {
        if (Context.Features.Get<IFormFeature>()?.Form is { } existing)
        {
            return existing[TokenQueryParameter];
        }

        var maxBodyBytes = ResolveMaxBodyBytes();
        if (Request.Body.CanSeek)
        {
            if (Request.Body.Length - Request.Body.Position > maxBodyBytes)
            {
                return default;
            }
        }
        else
        {
            Request.EnableBuffering(FormTokenBufferThresholdBytes, maxBodyBytes);
        }

        var scanner = new UrlEncodedFormFieldScanner(TokenQueryParameter, ResolvePreAuthenticationScanBytes(maxBodyBytes));
        var values = await scanner.ReadDistinctValuesAsync(Request.Body, Context.RequestAborted).ConfigureAwait(false);
        _formTokenSearchStoppedBeforeEnd = scanner.StoppedBeforeEnd;
        return values;
    }

    // The caller is unknown while the token is looked for, so the search stops at the ceiling an anonymous
    // caller gets. The route's own ceiling still bounds the buffered body the handler reads after sign-in.
    private long ResolvePreAuthenticationScanBytes(long maxBodyBytes)
        => Math.Min(maxBodyBytes, LimitsEnforcementMiddleware.ResolveReadOnlyCeiling(Limits));

    // The search before sign-in covers only the start of a large form. Once its token has signed the caller
    // in, the rest is read under the route's own ceiling so a different token later in the form is refused.
    private async Task<bool> RestOfFormCarriesAnotherTokenAsync()
    {
        if (!_formTokenSearchStoppedBeforeEnd)
        {
            return false;
        }

        try
        {
            var wholeForm = new UrlEncodedFormFieldScanner(TokenQueryParameter, ResolveMaxBodyBytes());
            Request.Body.Position = 0;
            var values = await wholeForm.ReadDistinctValuesAsync(Request.Body, Context.RequestAborted).ConfigureAwait(false);
            return values.Count > 1;
        }
        catch (IOException) when (!Context.RequestAborted.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            Request.Body.Position = 0;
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

    private (string? Token, bool HasConflictingValues, bool HasMalformedHeader, PortalTokenTransport Transport) ReadHeadersBesideAnotherCredential()
    {
        var geoServices = ReadGeoServicesHeader();
        var hasGeoServices = Request.Headers.ContainsKey(GeoServicesAuthorizationHeader);
        if (geoServices.HasMalformedHeader || geoServices.HasConflictingValues)
        {
            return geoServices;
        }

        var judgeBearer = !ApiKeyAuthenticationFailure.IsBearerAuthenticated(Context)
            && !ApiKeyAuthenticationFailure.IsEndpointOwnedBearerPath(Request.Path);
        if (!judgeBearer)
        {
            return geoServices;
        }

        var bearer = ReadAuthorizationBearerHeader();
        if (bearer.HasMalformedHeader || bearer.HasConflictingValues)
        {
            return bearer;
        }

        if (hasGeoServices && bearer.Token is not null && !string.Equals(geoServices.Token, bearer.Token, StringComparison.Ordinal))
        {
            return (null, true, false, PortalTokenTransport.GeoServicesHeader);
        }

        return hasGeoServices ? geoServices : bearer;
    }

    private (string? Token, bool HasConflictingValues, bool HasMalformedHeader, PortalTokenTransport Transport) ReadAuthorizationBearerHeader()
    {
        var bearer = ApiKeyAuthenticationFailure.InspectAuthorizationBearerHeaders(Request.Headers.Authorization);
        return !bearer.HasBearer
            ? (null, false, false, PortalTokenTransport.Authorization)
            : (bearer.Token, bearer.HasConflict, bearer.HasMalformed, PortalTokenTransport.Authorization);
    }
}

// The token this request carried in its form body, kept so later checks see it without reading the body again.
internal sealed record PresentedFormToken(string Token);

internal enum PortalTokenTransport
{
    Query,
    GeoServicesHeader,
    Authorization,
    Form,
}
