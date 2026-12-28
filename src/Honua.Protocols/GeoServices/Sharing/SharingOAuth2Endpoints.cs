// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.Sharing;

internal static class SharingOAuth2Endpoints
{
    private const string JsonContentType = "application/json";

    public static IEndpointRouteBuilder MapSharingOAuth2Endpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var oauthGroup = endpoints.MapGroup(string.Empty)
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance, CredentialResponseCacheMetadata.Instance)
            // NoCache is required: every route in this group either issues or
            // consumes a caller-bound credential, so none of the responses is a pure
            // function of the request URL the shared output cache keys on.
            .CacheOutput(static policy => policy.NoCache())
            .AddEndpointFilter(EnforcePortalOAuth2GateAsync);

        oauthGroup.MapGet(PortalOAuthRoutes.AuthorizePath, HandleAuthorizeAsync)
            .WithMetadata(new HeadRequestRejectedEndpointMetadata([HttpMethods.Get]))
            .WithDisplayName("ArcGIS Portal OAuth2 Authorize")
            .WithName("SharingRestOAuth2Authorize")
            .WithSummary("Initiate the ArcGIS named-user authorization-code flow")
            .WithDescription("Delegates identity to the configured OIDC provider (auth-code + PKCE) and returns an ArcGIS authorization code to the client redirect URI.")
            .WithTags("GeoServices Sharing")
            .AllowAnonymous()
            .Produces(StatusCodes.Status302Found)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound);

        oauthGroup.MapGet(PortalOAuthRoutes.CallbackPath, HandleCallbackAsync)
            .WithMetadata(new HeadRequestRejectedEndpointMetadata([HttpMethods.Get]))
            .WithDisplayName("ArcGIS Portal OAuth2 Callback")
            .WithName("SharingRestOAuth2Callback")
            .WithSummary("OIDC provider return endpoint for the ArcGIS named-user flow")
            .WithTags("GeoServices Sharing")
            .AllowAnonymous()
            .Produces(StatusCodes.Status302Found)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound);

        // RFC 6749 §4.1.3: the token endpoint MUST be reached via POST only.
        // A GET registration would expose auth codes, client_secret, and
        // refresh tokens as URL query-string parameters — logged verbatim by
        // every proxy, CDN, and access-log middleware in the chain (CWE-598).
        // BH7-001: GET registration removed; POST-only enforced.
        oauthGroup.MapPost(PortalOAuthRoutes.TokenPath, HandleTokenAsync)
            .WithDisplayName("ArcGIS Portal OAuth2 Token")
            .WithName("SharingRestOAuth2TokenPost")
            .WithSummary("Exchange an authorization code or refresh token for a portal access token")
            .WithDescription("Returns the Esri-shaped { access_token, expires_in, refresh_token? } envelope; access_token is minted via IPortalTokenIssuer. POST-only per RFC 6749 §4.1.3.")
            .WithTags("GeoServices Sharing")
            .AllowAnonymous()
            .Produces<OAuth2TokenResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces<OAuth2ErrorResponse>(StatusCodes.Status400BadRequest, JsonContentType)
            .Produces(StatusCodes.Status404NotFound);

        oauthGroup.MapGet("/sharing/rest/oauth2/userinfo", HandleUserInfoAsync)
            .WithDisplayName("ArcGIS Portal OAuth2 User Info")
            .WithName("SharingRestOAuth2UserInfoGet")
            .WithSummary("Return the authenticated OAuth user")
            .WithTags("GeoServices Sharing")
            .AllowAnonymous()
            .Produces<OAuth2UserInfoResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized);

        oauthGroup.MapPost("/sharing/rest/oauth2/userinfo", HandleUserInfoAsync)
            .WithDisplayName("ArcGIS Portal OAuth2 User Info (POST)")
            .WithName("SharingRestOAuth2UserInfoPost")
            .WithSummary("Return the authenticated OAuth user")
            .WithTags("GeoServices Sharing")
            .AllowAnonymous()
            .Produces<OAuth2UserInfoResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized);

        oauthGroup.MapPost(PortalOAuthRoutes.RevokePath, HandleRevokeAsync)
            .WithDisplayName("ArcGIS Portal OAuth2 Token Revocation")
            .WithName("SharingRestOAuth2Revoke")
            .WithSummary("RFC 7009 per-token revocation for opaque and JWT access tokens and refresh tokens")
            .WithDescription("Immediately invalidates the presented access or refresh token so it fails every subsequent authorization check. Per RFC 7009 Â§2.2 a revocation request returns 200 for an unknown or already-revoked token. If the authoritative store cannot confirm deletion, the endpoint returns 503 so the caller can retry (#6164). The presented token value is the authorization to revoke it (#2155).")
            .WithTags("GeoServices Sharing")
            .AllowAnonymous()
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        oauthGroup.MapPost(PortalOAuthRoutes.IntrospectPath, HandleIntrospectAsync)
            .WithDisplayName("ArcGIS Portal OAuth2 Token Introspection")
            .WithName("SharingRestOAuth2Introspect")
            .WithSummary("RFC 7662 token introspection for opaque and JWT access tokens")
            .WithDescription("Returns { active } plus token metadata when the presented token is live and not revoked; { active: false } otherwise. Off by default; requires admin authorization when enabled (#1890).")
            .WithTags("GeoServices Sharing")
            .RequireAdminAuthorization()
            .Produces<OAuth2IntrospectionResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .WithRouteAgentRule("Changes nothing.");

        return endpoints;
    }

    internal static async ValueTask<object?> EnforcePortalOAuth2GateAsync(
        EndpointFilterInvocationContext invocationContext,
        EndpointFilterDelegate next)
    {
        var context = invocationContext.HttpContext;
        var tokenOptions = context.RequestServices.GetService<IOptions<PortalTokenAuthenticationOptions>>()?.Value;
        if (tokenOptions is not { Enabled: true })
        {
            return StandardErrorHelpers.CreateNotFound(context, "Portal OAuth2 is disabled.");
        }

        var logger = context.RequestServices.GetRequiredService<ILogger<SharingRestLog>>();
        var entitlementFailure = LicenseGate.RequireEntitlement(
            context,
            SharingRestEndpoints.EntitlementKey,
            SharingRestEndpoints.EntitlementFeatureName,
            logger);
        if (entitlementFailure is not null)
        {
            return entitlementFailure;
        }

        if (tokenOptions.RequireHttps && !context.Request.IsHttps)
        {
            PortalTokenLog.TokenIssuanceRejected(logger, "https required");
            return StandardErrorHelpers.CreateForbidden(context, "OAuth2 endpoints require a secure (HTTPS) transport.");
        }

        return await next(invocationContext).ConfigureAwait(false);
    }

    private static async Task<IResult> HandleRevokeAsync(
        HttpContext context,
        [FromServices] PortalOAuthRevocationService revocationService,
        [FromServices] IOptions<PortalTokenAuthenticationOptions> tokenOptions,
        [FromServices] ILogger<SharingRestLog> logger)
    {
        // Revocation shares the OAuth2 surface gate: when the portal-token surface is
        // disabled the endpoint 404s so it is never a silent discovery surface.
        if (!tokenOptions.Value.Enabled)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Portal OAuth2 is disabled.");
        }

        string? token;
        string? tokenTypeHint;
        if (HttpMethods.IsPost(context.Request.Method) && context.Request.HasFormContentType)
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            token = ReadFirst(form["token"]);
            tokenTypeHint = ReadFirst(form["token_type_hint"]);
        }
        else
        {
            // RFC 7009 §2.1: parameters travel in the form body only, never in the URL.
            token = tokenTypeHint = null;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return OAuth2Error("invalid_request", "token is required.");
        }

        try
        {
            await revocationService.RevokeAsync(token, tokenTypeHint, context.RequestAborted).ConfigureAwait(false);
        }
        catch (ServiceUnavailableException)
        {
            // The shared store could not confirm deletion. 200 here would leave the
            // token valid cluster-wide while telling the holder it was revoked.
            // 503 is retryable; the body stays generic.
            return StandardErrorHelpers.CreateServiceUnavailable(
                context,
                "Token revocation is temporarily unavailable.",
                retryable: true);
        }

        // RFC 7009 Â§2.2: the authorization server responds with HTTP 200 for a
        // successful revocation as well as for an unknown/already-revoked token, so a
        // caller can never probe token validity through this endpoint.
        return Results.Ok();
    }

    internal static async Task<IResult> HandleIntrospectAsync(
        HttpContext context,
        [FromServices] PortalTokenIntrospectionService introspectionService,
        [FromServices] IOptions<PortalTokenAuthenticationOptions> tokenOptions,
        [FromServices] ILogger<SharingRestLog> logger)
    {
        // The whole introspection surface is off by default; when disabled it 404s
        // so it is never a silent discovery surface (RFC 7662 Â§4: the endpoint must
        // be protected, and Honua keeps it absent unless explicitly enabled).
        if (!tokenOptions.Value.Enabled || !introspectionService.IntrospectionEnabled)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Token introspection is not enabled.");
        }

        string? token;
        if (HttpMethods.IsPost(context.Request.Method) && context.Request.HasFormContentType)
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            token = ReadFirst(form["token"]);
        }
        else
        {
            // RFC 7662 §2.1: the token travels in the form body only, never in the URL.
            token = null;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return OAuth2Error("invalid_request", "token is required.");
        }

        var result = await introspectionService.IntrospectAsync(token, context.RequestAborted).ConfigureAwait(false);

        // RFC 7662 §2.2: an inactive or cross-tenant token returns only { "active": false } — no
        // other detail is leaked, regardless of whether it was unknown, expired,
        // revoked, forged, or outside the caller's tenant scope.
        if (result is null || !IsIntrospectionVisibleToCaller(context, result))
        {
            return Results.Json(
                new OAuth2IntrospectionResponse { Active = false },
                SharingRestJsonContext.Default.OAuth2IntrospectionResponse,
                contentType: JsonContentType);
        }

        var authority = result.Permissions.Count > 0 ? result.Permissions : result.Roles;
        var response = new OAuth2IntrospectionResponse
        {
            Active = true,
            Sub = result.PrincipalId,
            Username = result.PrincipalId,
            Scope = authority.Count > 0 ? string.Join(' ', authority) : null,
            TokenType = "Bearer",
            Exp = result.ExpiresAt.ToUnixTimeSeconds(),
        };

        return Results.Json(response, SharingRestJsonContext.Default.OAuth2IntrospectionResponse, contentType: JsonContentType);
    }

    private static bool IsIntrospectionVisibleToCaller(HttpContext context, PortalTokenIntrospection result)
    {
        var tenantOptions = context.RequestServices.GetService<IOptions<TenantContextOptions>>()?.Value;
        if (PlatformAdminAuthorization.IsAuthorized(context.User, tenantOptions))
        {
            return true;
        }

        var callerTenant = PlatformAdminAuthorization.ResolveTenantId(context.User, tenantOptions);
        return !string.IsNullOrWhiteSpace(callerTenant)
            && !string.IsNullOrWhiteSpace(result.TenantId)
            && string.Equals(result.TenantId, callerTenant, StringComparison.OrdinalIgnoreCase);
    }

    // Active registered clients validate against their own registered redirect URIs.
    // Unregistered labels (desktop/mobile app ids) fall back to the deployment allow-list.
    // An unvalidated or disallowed redirect_uri is refused directly and never redirected to (RFC 6749 §4.1.2.1).
    private static async Task<IResult?> ValidateAuthorizeClientAndRedirectAsync(
        HttpContext context,
        string clientId,
        string redirectUri)
    {
        var services = context.RequestServices;
        var check = await services.GetRequiredService<PortalOAuthClientBinding>()
            .CheckWithRegistrationAsync(
                new PortalOAuthClientCheck(clientId, PortalOAuthNamedUserStep.Authorize, redirectUri),
                context.RequestAborted)
            .ConfigureAwait(false);
        if (check.Decision is PortalOAuthClientDecision.Allowed)
        {
            return check.RegistrationKind == PortalOAuthClientRegistrationKind.Registered
                ? null
                : ValidateDeploymentRedirect(context, redirectUri);
        }

        if (check.Decision is PortalOAuthClientDecision.GrantNotAllowed)
        {
            return RedirectError(context, redirectUri, ReadFirst(context.Request.Query["state"]),
                "unauthorized_client", "This client is not authorized to use the authorization_code grant.");
        }

        SharingRestLog.OAuthClientRejected(services.GetRequiredService<ILogger<SharingRestLog>>(), check.Decision);
        return StandardErrorHelpers.CreateBadRequest(
            context,
            check.Decision is PortalOAuthClientDecision.RedirectNotRegistered
                ? "redirect_uri is not registered for this client."
                : "client_id is not a registered, active client.");
    }

    private static IResult? ValidateDeploymentRedirect(HttpContext context, string redirectUri)
    {
        var services = context.RequestServices;
        var allowedRedirects = services.GetRequiredService<IOptions<PortalTokenAuthenticationOptions>>()
            .Value.OAuth2.AllowedRedirectUris;
        if (PortalOAuthRedirectUriValidator.IsAllowed(redirectUri, allowedRedirects))
        {
            return null;
        }

        SharingRestLog.OAuthRedirectUriRejected(services.GetRequiredService<ILogger<SharingRestLog>>());
        return StandardErrorHelpers.CreateBadRequest(context, "redirect_uri is not registered for this deployment.");
    }

    private static async Task<IResult> HandleAuthorizeAsync(
        HttpContext context,
        [FromServices] PortalOAuthBroker broker,
        [FromServices] IOptions<PortalTokenAuthenticationOptions> tokenOptions,
        [FromServices] ILogger<SharingRestLog> logger)
    {
        if (!tokenOptions.Value.Enabled)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Portal OAuth2 is disabled.");
        }

        if (!broker.IsConfigured)
        {
            // No OIDC provider means there is no named-user identity to broker.
            return StandardErrorHelpers.CreateNotFound(context, "Portal OAuth2 named-user login is not configured.");
        }

        var query = context.Request.Query;
        var clientId = ReadFirst(query["client_id"]);
        var redirectUri = ReadFirst(query["redirect_uri"]);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(redirectUri))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "client_id and redirect_uri are required.");
        }

        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var parsedRedirectUri)
            || !string.IsNullOrEmpty(parsedRedirectUri.Fragment)
            || !string.IsNullOrEmpty(parsedRedirectUri.UserInfo))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "redirect_uri must be an absolute URI without fragment or user info.");
        }

        if (await ValidateAuthorizeClientAndRedirectAsync(context, clientId, redirectUri).ConfigureAwait(false) is { } clientRefusal)
        {
            return clientRefusal;
        }

        // response_type is validated only after the redirect_uri allow-list check so
        // the error redirect below can never target an unvalidated URI (RFC 6749
        // Â§4.1.2.1 requires validating redirect_uri before redirecting errors to it).
        var responseType = ReadFirst(query["response_type"]);
        if (responseType is not null && !string.Equals(responseType, "code", StringComparison.Ordinal))
        {
            return RedirectError(context, redirectUri, ReadFirst(query["state"]),
                "unsupported_response_type", "Only response_type=code is supported.");
        }

        // Hard PKCE requirement: when enabled, every authorization-code flow
        // must register a PKCE code_challenge up front so the matching code_verifier
        // is enforced at the token endpoint. Without this an intercepted code could
        // be redeemed by an attacker.
        var codeChallenge = ReadFirst(query["code_challenge"]);
        var codeChallengeMethod = ReadFirst(query["code_challenge_method"]);
        if (tokenOptions.Value.OAuth2.RequirePkce && string.IsNullOrWhiteSpace(codeChallenge))
        {
            return RedirectError(context, redirectUri, ReadFirst(query["state"]),
                "invalid_request", "code_challenge is required (PKCE).");
        }

        if (!string.IsNullOrWhiteSpace(codeChallenge)
            && !string.Equals(codeChallengeMethod, "S256", StringComparison.Ordinal))
        {
            return RedirectError(context, redirectUri, ReadFirst(query["state"]),
                "invalid_request", "code_challenge_method must be S256 (PKCE).");
        }

        var request = new PortalOAuthAuthorizeRequest(
            ClientId: clientId,
            RedirectUri: redirectUri,
            State: ReadFirst(query["state"]),
            CodeChallenge: codeChallenge,
            CodeChallengeMethod: codeChallengeMethod,
            ProviderKey: ReadFirst(query["provider"]),
            ExpirationMinutes: ParseExpirationMinutes(ReadFirst(query["expiration"])));

        var idpAuthorizeUrl = await broker
            .BeginAuthorizeAsync(request, path => BuildAbsoluteUri(context, path), context.RequestAborted)
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(idpAuthorizeUrl))
        {
            return RedirectError(context, redirectUri, request.State,
                "temporarily_unavailable", "Identity provider is unavailable.");
        }

        return Results.Redirect(idpAuthorizeUrl);
    }

    private static async Task<IResult> HandleCallbackAsync(
        HttpContext context,
        [FromServices] PortalOAuthBroker broker,
        [FromServices] IOptions<PortalTokenAuthenticationOptions> tokenOptions,
        [FromServices] ILogger<SharingRestLog> logger)
    {
        if (!tokenOptions.Value.Enabled || !broker.IsConfigured)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Portal OAuth2 named-user login is not configured.");
        }

        var query = context.Request.Query;

        // An IdP denial still carries the combined state. Recover the broker session
        // and send the error to the allow-listed client redirect. A missing or
        // unknown session stays a JSON 400 so the error cannot choose its own target.
        var idpError = ReadFirst(query["error"]);
        if (idpError is not null)
        {
            var errorResult = await broker.RedirectIdpErrorAsync(
                ReadFirst(query["state"]),
                idpError,
                context.RequestAborted).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(errorResult.RedirectUri))
            {
                return Results.Redirect(errorResult.RedirectUri);
            }

            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Authentication failed with the identity provider.");
        }

        var result = await broker
            .CompleteCallbackAsync(
                ReadFirst(query["state"]),
                ReadFirst(query["code"]),
                path => BuildAbsoluteUri(context, path),
                context.RequestAborted)
            .ConfigureAwait(false);

        // A validated client redirect (success or a post-session failure) is
        // delivered to that URI. Failures before the redirect is known stay here.
        if (!string.IsNullOrWhiteSpace(result.RedirectUri))
        {
            return Results.Redirect(result.RedirectUri);
        }

        return StandardErrorHelpers.CreateBadRequest(
            context,
            result.ErrorDescription ?? "Authorization could not be completed.");
    }

    private static async Task<IResult> HandleTokenAsync(
        HttpContext context,
        [FromServices] PortalOAuthTokenService tokenService,
        [FromServices] IOptions<PortalTokenAuthenticationOptions> tokenOptions,
        [FromServices] ILogger<SharingRestLog> logger)
    {
        if (!tokenOptions.Value.Enabled)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Portal OAuth2 is disabled.");
        }

        var request = await ReadTokenRequestAsync(context).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(request.GrantType))
        {
            return OAuth2Error("invalid_request", "grant_type is required.");
        }

        // The client_credentials grant (ADR-0053) binds the issued token to the
        // calling service's IP, so resolve it from the connection here where the
        // HttpContext is available.
        request = request with { ClientIp = context.Connection.RemoteIpAddress?.ToString() };

        var binding = ResolveBinding(context, request.RedirectUri);
        var result = await tokenService.ExchangeAsync(request, binding, context.RequestAborted).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return OAuth2Error(result.Error!, result.ErrorDescription!);
        }

        var response = new OAuth2TokenResponse
        {
            AccessToken = result.AccessToken!,
            ExpiresIn = result.ExpiresInSeconds,
            RefreshToken = result.RefreshToken,
            Scope = result.Scope,
            Username = result.Username,
            Ssl = context.Request.IsHttps,
        };

        return Results.Json(response, SharingRestJsonContext.Default.OAuth2TokenResponse, contentType: JsonContentType);
    }

    private static async Task<IResult> HandleUserInfoAsync(
        HttpContext context,
        [FromServices] IPortalTokenIssuer tokenIssuer,
        [FromServices] IOptions<PortalTokenAuthenticationOptions> tokenOptions)
    {
        if (!tokenOptions.Value.Enabled)
        {
            return StandardErrorHelpers.CreateNotFound(context, "Portal OAuth2 is disabled.");
        }

        var token = await ReadUserInfoTokenAsync(context).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token))
        {
            return OAuth2UserInfoError(StatusCodes.Status400BadRequest, "invalid_request", "An access token is required.");
        }

        var validation = await tokenIssuer.ValidateAsync(
            token,
            new PortalTokenBinding(
                context.Request.Headers.Referer.FirstOrDefault(),
                context.Connection.RemoteIpAddress?.ToString()),
            context.RequestAborted).ConfigureAwait(false);
        if (validation is null)
        {
            return OAuth2UserInfoError(StatusCodes.Status401Unauthorized, "invalid_token", "The access token is invalid or expired.");
        }

        var principal = validation.Principal;

        var username = ResolveUserInfoUsername(principal);
        var response = new OAuth2UserInfoResponse
        {
            Subject = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? username,
            Username = username,
            Name = principal.FindFirstValue("display_name")
                ?? principal.FindFirstValue("name")
                ?? principal.Identity?.Name
                ?? username,
        };

        return Results.Json(response, SharingRestJsonContext.Default.OAuth2UserInfoResponse, contentType: JsonContentType);
    }

    private static async Task<string?> ReadUserInfoTokenAsync(HttpContext context)
    {
        // OIDC Core 5.3.1 makes the Authorization header the PREFERRED way to present
        // the access token and the form body an alternative, so a form-encoded POST
        // that carries a bearer header must still be accepted. Returning early on the
        // form values alone rejected exactly that request with invalid_request, which
        // is the shape desktop GSR clients and the portal-sharing matrix case both send.
        if (HttpMethods.IsPost(context.Request.Method) && context.Request.HasFormContentType)
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            var fromForm = ReadFirst(form["access_token"]) ?? ReadFirst(form["token"]);
            if (!string.IsNullOrWhiteSpace(fromForm))
            {
                return fromForm;
            }
        }

        return ReadBearerToken(context.Request.Headers["Authorization"])
            ?? ReadBearerToken(context.Request.Headers["X-Esri-Authorization"])
            ?? ReadFirst(context.Request.Query["access_token"])
            ?? ReadFirst(context.Request.Query["token"]);
    }

    private static string? ReadBearerToken(StringValues value)
    {
        var header = ReadFirst(value);
        return header is not null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header["Bearer ".Length..].Trim()
            : null;
    }

    private static string ResolveUserInfoUsername(ClaimsPrincipal principal)
        => ServiceDataEditorAuthorization.ResolveReadableLogin(principal)
            ?? principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal.FindFirstValue("sub")
            ?? principal.Identity?.Name
            ?? "user";

    private static IResult OAuth2UserInfoError(int statusCode, string error, string description)
    {
        return Results.Json(
            new OAuth2ErrorResponse { Error = error, ErrorDescription = description },
            SharingRestJsonContext.Default.OAuth2ErrorResponse,
            contentType: JsonContentType,
            statusCode: statusCode);
    }

    private static async Task<PortalOAuthTokenRequest> ReadTokenRequestAsync(HttpContext context)
    {
        string? grantType;
        string? code;
        string? codeVerifier;
        string? redirectUri;
        string? clientId;
        string? refreshToken;
        string? clientSecret;
        string? scope;

        if (HttpMethods.IsPost(context.Request.Method) && context.Request.HasFormContentType)
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            grantType = ReadFirst(form["grant_type"]);
            code = ReadFirst(form["code"]);
            codeVerifier = ReadFirst(form["code_verifier"]);
            redirectUri = ReadFirst(form["redirect_uri"]);
            clientId = ReadFirst(form["client_id"]);
            refreshToken = ReadFirst(form["refresh_token"]);
            clientSecret = ReadFirst(form["client_secret"]);
            scope = ReadFirst(form["scope"]);
        }
        else
        {
            // RFC 6749 §4.1.3 and §6: token request parameters travel in the form body only.
            // The query string is never read, so codes, refresh tokens and client secrets stay
            // out of URLs; the request then fails validation as an incomplete grant.
            grantType = code = codeVerifier = redirectUri = clientId = refreshToken = clientSecret = scope = null;
        }

        // RFC 6749 Â§2.3.1: a confidential client MAY present its credentials via HTTP
        // Basic auth instead of the request body. When present and the body omitted
        // them, use the Basic-auth client_id/client_secret (body values win when both
        // are supplied, matching the existing body-first parsing above).
        if (TryReadBasicCredentials(context, out var basicClientId, out var basicClientSecret))
        {
            clientId ??= basicClientId;
            clientSecret ??= basicClientSecret;
        }

        // GSR clients omit grant_type when sending a refresh_token; default
        // accordingly so the legacy refresh shape still works.
        if (string.IsNullOrWhiteSpace(grantType) && !string.IsNullOrWhiteSpace(refreshToken))
        {
            grantType = "refresh_token";
        }

        return new PortalOAuthTokenRequest(
            GrantType: grantType ?? string.Empty,
            Code: code,
            CodeVerifier: codeVerifier,
            RedirectUri: redirectUri,
            ClientId: clientId,
            RefreshToken: refreshToken,
            // Desktop and mobile GSR clients request a refresh token by sending the issuance
            // expiration on the authorization-code grant; we always offer one for the
            // authorization-code grant so long-lived clients work without a re-login.
            IncludeRefreshToken: true,
            ClientSecret: clientSecret,
            Scope: scope,
            // ClientIp is resolved from the connection in HandleTokenAsync where the
            // HttpContext is available.
            ClientIp: null);
    }

    private static bool TryReadBasicCredentials(HttpContext context, out string? clientId, out string? clientSecret)
    {
        clientId = null;
        clientSecret = null;

        var header = context.Request.Headers.Authorization.FirstOrDefault();
        const string basicPrefix = "Basic ";
        if (string.IsNullOrWhiteSpace(header) ||
            !header.StartsWith(basicPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string decoded;
        try
        {
            decoded = System.Text.Encoding.UTF8.GetString(
                Convert.FromBase64String(header[basicPrefix.Length..].Trim()));
        }
        catch (FormatException)
        {
            return false;
        }

        var separator = decoded.IndexOf(':', StringComparison.Ordinal);
        if (separator < 0)
        {
            return false;
        }

        clientId = decoded[..separator];
        clientSecret = decoded[(separator + 1)..];
        return !string.IsNullOrWhiteSpace(clientSecret);
    }

    private static IResult OAuth2Error(string error, string description)
    {
        // OAuth2 (RFC 6749 Â§5.2) error responses are 400 with a JSON
        // { error, error_description } body.
        var response = new OAuth2ErrorResponse
        {
            Error = error,
            ErrorDescription = description,
        };
        return Results.Json(
            response,
            SharingRestJsonContext.Default.OAuth2ErrorResponse,
            contentType: JsonContentType,
            statusCode: StatusCodes.Status400BadRequest);
    }

    private static IResult RedirectError(HttpContext context, string? redirectUri, string? state, string error, string description)
    {
        // When a usable redirect_uri is present the OAuth2 spec requires the error
        // to be delivered there; otherwise fall back to a direct 400.
        if (!string.IsNullOrWhiteSpace(redirectUri) && Uri.TryCreate(redirectUri, UriKind.Absolute, out _))
        {
            var url = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(
                redirectUri,
                new Dictionary<string, string?>
                {
                    ["error"] = error,
                    ["error_description"] = description,
                    ["state"] = state,
                });
            return Results.Redirect(url);
        }

        return StandardErrorHelpers.CreateBadRequest(context, description);
    }

    private static string ResolveBinding(HttpContext context, string? redirectUri)
    {
        // Bind the issued token to the redirect host (the GSR client origin) when
        // available, falling back to the request referer, then the client IP-as-host
        // so the token still validates on the request path.
        if (!string.IsNullOrWhiteSpace(redirectUri))
        {
            return redirectUri;
        }

        var referer = context.Request.Headers.Referer.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(referer))
        {
            return referer;
        }

        return BaseUrlResolver.GetBaseUrl(context);
    }

    private static int? ParseExpirationMinutes(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
            parsed > 0)
        {
            return parsed;
        }

        return null;
    }

    private static string BuildAbsoluteUri(HttpContext context, string path)
        => $"{BaseUrlResolver.GetBaseUrl(context).TrimEnd('/')}{path}";

    private static string? ReadFirst(StringValues values)
    {
        var value = values.FirstOrDefault();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
