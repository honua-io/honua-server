// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Encodings.Web;
using Honua.Core.Features.Security.Abstractions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication;

internal sealed record AdminOidcSessionRefreshRequest(
    HttpContext Context,
    string SessionId,
    AdminAuthAuthenticatedSession Session);

internal interface IAdminOidcSessionRefresher
{
    // Returns null only when the session has ended; an identity provider that cannot answer throws
    // AdminSessionVerificationUnavailableException.
    Task<AdminAuthAuthenticatedSession?> TryRefreshAsync(
        AdminOidcSessionRefreshRequest request,
        CancellationToken cancellationToken);
}

internal sealed class AdminAuthSessionAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    AdminAuthSessionStore sessionStore) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private readonly AdminAuthSessionStore _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Cookies.TryGetValue(AdminAuthSessionStore.AuthSessionCookieName, out var sessionId) ||
            string.IsNullOrWhiteSpace(sessionId))
        {
            return AuthenticateResult.NoResult();
        }

        if (AdminSessionCrossSiteRequestGuard.IsCrossSiteUnsafeRequest(Request))
        {
            AdminAuthSessionLog.CrossSiteUnsafeRequestRefused(Logger);
            return AuthenticateResult.Fail("Cross-site admin session requests are not allowed.");
        }

        AdminAuthAuthenticatedSession? session;
        try
        {
            session = await ResolveActiveSessionAsync(sessionId, Context.RequestAborted).ConfigureAwait(false);
        }
        catch (AdminSessionVerificationUnavailableException outage)
        {
            AdminAuthSessionLog.SessionVerificationUnavailable(Logger, outage);
            AdminSessionVerificationOutage.Mark(Context);
            return AuthenticateResult.Fail("The admin session could not be verified.");
        }

        if (session is null)
        {
            await _sessionStore.RemoveAuthenticatedSessionAsync(sessionId, Context.RequestAborted).ConfigureAwait(false);
            DeleteSessionCookie();
            return AuthenticateResult.NoResult();
        }

        return await ProjectTicketAsync(sessionId, session).ConfigureAwait(false);
    }

    private async Task<AdminAuthAuthenticatedSession?> ResolveActiveSessionAsync(
        string sessionId,
        CancellationToken cancellationToken)
    {
        var session = await _sessionStore.GetAuthenticatedSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session is null || session.Claims is null || session.Claims.Length == 0)
        {
            return null;
        }

        if (session.Origin == AdminAuthSessionOrigin.Builtin)
        {
            return await IsAdminPasswordCurrentAsync(session.AdminPasswordVersion, cancellationToken).ConfigureAwait(false)
                ? session
                : null;
        }

        if (await _sessionStore.IsPrincipalRevokedAsync(
                new PrincipalRevocationCheck
                {
                    Claims = session.Claims,
                    IssuedAt = session.IssuedAt ?? DateTimeOffset.MinValue,
                },
                cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return await RefreshWhenDueAsync(sessionId, session, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AdminAuthAuthenticatedSession?> RefreshWhenDueAsync(
        string sessionId,
        AdminAuthAuthenticatedSession session,
        CancellationToken cancellationToken)
    {
        var now = (Context.RequestServices?.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        if (!session.RequiresIdpRefresh(now))
        {
            return session;
        }

        var refresher = Context.RequestServices?.GetService<IAdminOidcSessionRefresher>();
        var refreshed = refresher is null
            ? null
            : await refresher.TryRefreshAsync(
                new AdminOidcSessionRefreshRequest(Context, sessionId, session),
                cancellationToken).ConfigureAwait(false);
        return refreshed is { Claims.Length: > 0 } ? refreshed : null;
    }

    private async Task<bool> IsAdminPasswordCurrentAsync(string? version, CancellationToken cancellationToken)
    {
        var apiKeyOptions = Context.RequestServices?.GetService<IOptions<ApiKeyAuthenticationOptions>>();
        if (apiKeyOptions is null || version is null)
        {
            return false;
        }

        string? password;
        try
        {
            password = await PortalCredentialSourceVersion.ResolveAdminPasswordAsync(
                apiKeyOptions.Value,
                Context.RequestServices!.GetService<IConnectionSecretResolver>(),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception unreadable) when (unreadable is not OutOfMemoryException and not OperationCanceledException)
        {
            throw new AdminSessionVerificationUnavailableException("The administrator password could not be read.", unreadable);
        }

        return !string.IsNullOrEmpty(password)
            && string.Equals(version, PortalCredentialSourceVersion.ForAdminPassword(password), StringComparison.Ordinal);
    }

    private async Task<AuthenticateResult> ProjectTicketAsync(string sessionId, AdminAuthAuthenticatedSession session)
    {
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
