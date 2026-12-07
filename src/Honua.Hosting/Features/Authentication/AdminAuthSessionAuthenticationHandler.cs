// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication;

internal sealed record AdminOidcSessionRefreshRequest(
    HttpContext Context,
    string SessionId,
    AdminAuthAuthenticatedSession Session);

internal interface IAdminOidcSessionRefresher
{
    Task<AdminAuthAuthenticatedSession?> TryRefreshAsync(
        AdminOidcSessionRefreshRequest request,
        CancellationToken cancellationToken);
}

internal sealed class AdminAuthSessionAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AdminAuthSessionStore sessionStore,
    IAdminOidcSessionRefresher? sessionRefresher = null,
    TimeProvider? timeProvider = null) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private readonly AdminAuthSessionStore _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
    private readonly IAdminOidcSessionRefresher? _sessionRefresher = sessionRefresher;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Cookies.TryGetValue(AdminAuthSessionStore.AuthSessionCookieName, out var sessionId) ||
            string.IsNullOrWhiteSpace(sessionId))
        {
            return AuthenticateResult.NoResult();
        }

        // The SAML ACS issues this cookie SameSite=Lax, so a cross-site unsafe
        // request must not authenticate as the cookie's principal. Safe methods stay
        // authenticated; non-browser clients send neither Sec-Fetch-Site nor Origin.
        if (AdminSessionCrossSiteRequestGuard.IsCrossSiteUnsafeRequest(Request))
        {
            AdminAuthSessionLog.CrossSiteUnsafeRequestRefused(Logger);
            return AuthenticateResult.Fail("Cross-site admin session requests are not allowed.");
        }

        var session = await _sessionStore.GetAuthenticatedSessionAsync(sessionId, Context.RequestAborted).ConfigureAwait(false);
        if (session is null || session.Claims is null || session.Claims.Length == 0)
        {
            await _sessionStore.RemoveAuthenticatedSessionAsync(sessionId, Context.RequestAborted).ConfigureAwait(false);
            DeleteSessionCookie();
            return AuthenticateResult.NoResult();
        }

        if (session.RequiresIdpRefresh(_timeProvider.GetUtcNow()))
        {
            session = _sessionRefresher is null
                ? null
                : await _sessionRefresher.TryRefreshAsync(
                    new AdminOidcSessionRefreshRequest(Context, sessionId, session),
                    Context.RequestAborted).ConfigureAwait(false);
            if (session is null || session.Claims is null || session.Claims.Length == 0)
            {
                await _sessionStore.RemoveAuthenticatedSessionAsync(sessionId, Context.RequestAborted).ConfigureAwait(false);
                DeleteSessionCookie();
                return AuthenticateResult.NoResult();
            }
        }

        try
        {
            var principal = AdminAuthClaimsProjector.CreatePrincipal(session.Claims, Scheme.Name,
                session.Origin == AdminAuthSessionOrigin.Builtin ? "admin" : "oidc");
            Context.Features.Set(LiveStreamCredentialFeature.ForSecret("AdminSession", sessionId, session.EffectiveCredentialExpiresAt));
            return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
        }
        catch (ArgumentException ex)
        {
            AdminAuthSessionLog.ClaimsProjectionFailed(Logger, ex);
            await _sessionStore.RemoveAuthenticatedSessionAsync(sessionId, Context.RequestAborted).ConfigureAwait(false);
            DeleteSessionCookie();
            return AuthenticateResult.Fail("The admin session is invalid or expired.");
        }
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        if (Response.HasStarted)
        {
            return Task.CompletedTask;
        }

        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (Response.HasStarted)
        {
            return Task.CompletedTask;
        }

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    }

    private void DeleteSessionCookie()
    {
        Response.Cookies.Delete(AdminAuthSessionStore.AuthSessionCookieName, new CookieOptions
        {
            Path = "/"
        });
    }
}
