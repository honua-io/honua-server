// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Encodings.Web;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Authentication;

// A missing bearer or a disabled feature returns no result so other schemes can run; a bearer that fails validation fails the request.
internal sealed class OperatorBearerAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    OperatorBearerTokenService tokenService) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private readonly OperatorBearerTokenService _tokenService = tokenService
        ?? throw new ArgumentNullException(nameof(tokenService));

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!_tokenService.Enabled)
        {
            return AuthenticateResult.NoResult();
        }

        var bearer = ApiKeyAuthenticationFailure.InspectAuthorizationBearerHeaders(Request.Headers.Authorization);
        if (!bearer.HasBearer)
        {
            return AuthenticateResult.NoResult();
        }

        if (bearer.HasMalformed || bearer.HasConflict || bearer.Token is null)
        {
            return FailOperatorBearer(bearer.HasConflict
                ? "Conflicting Authorization Bearer header values were supplied."
                : "Malformed Authorization Bearer header.");
        }

        var token = bearer.Token;
        var validation = await _tokenService.TryValidateAsync(token).ConfigureAwait(false);
        if (validation is null)
        {
            return FailOperatorBearer("The operator bearer is invalid or expired.");
        }

        var issuedAt = ReadIssuedAt(token);
        if (validation.Binding.Session is { } binding && !await IsSessionLiveAsync(binding, validation, issuedAt).ConfigureAwait(false))
        {
            return FailOperatorBearer("The operator bearer's session has ended.");
        }

        if (validation.Binding.AdminPasswordVersion is { } version && !await IsAdminPasswordCurrentAsync(version).ConfigureAwait(false))
        {
            return FailOperatorBearer("The administrator password this operator bearer was issued from has changed.");
        }

        return CreateResult(validation, token);
    }

    private AuthenticateResult CreateResult(OperatorBearerValidation validation, string token)
    {
        try
        {
            var principal = AdminAuthClaimsProjector.CreatePrincipal(validation.Claims, Scheme.Name, "operator-bearer");
            if (principal.Identity is ClaimsIdentity identity)
            {
                // Token transport claims are deliberately excluded from the admin-session
                // projection, but MCP session binding still needs the issuer that this
                // concrete handler validated. Reintroduce that validator-owned value after
                // projection; no token/session claim can choose it.
                identity.AddClaim(new Claim("iss", _tokenService.ValidatedIssuer));

                // Re-stamp the upstream IdP issuer from the signed bearer so managed-user
                // revalidation and owner qualification resolve the original issuer-scoped account.
                if (!string.IsNullOrWhiteSpace(validation.SubjectIssuer))
                {
                    CanonicalSecurityActor.StampFrameworkClaim(
                        identity,
                        OwnerIdentityScope.SubjectIssuerClaim,
                        validation.SubjectIssuer);
                }
            }

            var expiry = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().ReadJsonWebToken(token).ValidTo;
            Context.Features.Set(StreamCredential(token, validation.Binding, new DateTimeOffset(expiry)));
            return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
        }
        catch (ArgumentException)
        {
            return FailOperatorBearer("The operator bearer is invalid.");
        }
    }

    private AuthenticateResult FailOperatorBearer(string message)
    {
        if (!ApiKeyAuthenticationFailure.IsEndpointOwnedBearerPath(Request.Path))
        {
            ApiKeyAuthenticationFailure.MarkRefusedBearerCredential(Context);
        }

        return AuthenticateResult.Fail(message);
    }

    // Fails closed: a session-bound bearer is refused when no session store can confirm the session.
    // A session-bound bearer ends with its session: sign-out deletes the bearer binding token,
    // whose stored hash is the binding's SHA-256.
    internal static LiveStreamCredentialFeature StreamCredential(string token, OperatorBearerBinding binding, DateTimeOffset expiresAt)
        => LiveStreamCredentialFeature.ForSecret("OperatorBearer", token, expiresAt) with
        {
            BackingCredential = binding.Session is { } session
                ? new("AdminSessionBearerBinding", LiveStreamInvalidation.Hash(session)) : null
        };

    private static DateTimeOffset ReadIssuedAt(string token)
    {
        var issuedAt = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().ReadJsonWebToken(token).IssuedAt;
        return issuedAt == DateTime.MinValue
            ? DateTimeOffset.MinValue
            : new DateTimeOffset(DateTime.SpecifyKind(issuedAt, DateTimeKind.Utc));
    }

    private async Task<bool> IsSessionLiveAsync(string binding, OperatorBearerValidation validation, DateTimeOffset issuedAt)
    {
        var sessions = Context.RequestServices.GetService<AdminAuthSessionStore>();
        if (sessions is null || !await sessions.IsOperatorBearerBindingLiveAsync(binding, Context.RequestAborted).ConfigureAwait(false))
        {
            return false;
        }

        var isBuiltin = validation.Claims.Any(static claim =>
            string.Equals(claim.Type, "auth_type", StringComparison.OrdinalIgnoreCase)
            && string.Equals(claim.Value, "admin", StringComparison.OrdinalIgnoreCase));
        if (isBuiltin)
        {
            return true;
        }

        return !await sessions.IsPrincipalRevokedAsync(
            new PrincipalRevocationCheck
            {
                Claims = validation.Claims,
                SubjectIssuer = validation.SubjectIssuer,
                IssuedAt = issuedAt,
            },
            Context.RequestAborted).ConfigureAwait(false);
    }

    // Fails closed like the session check: a bearer minted from the administrator password is refused
    // once the password is rotated or when its authority cannot be read.
    private async Task<bool> IsAdminPasswordCurrentAsync(string version)
    {
        var options = Context.RequestServices.GetService<IOptions<ApiKeyAuthenticationOptions>>();
        if (options is null)
        {
            return false;
        }

        string? resolved;
        try
        {
            resolved = await PortalCredentialSourceVersion.ResolveAdminPasswordAsync(
                options.Value,
                Context.RequestServices.GetService<IConnectionSecretResolver>(),
                Context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }

        return _tokenService.MatchesAdminPasswordVersionTag(version, resolved);
    }

    // Challenge and forbidden handlers guard HasStarted because ASP.NET challenges each scheme in turn and a preceding scheme may already have written the response.
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (Response.HasStarted)
        {
            return Task.CompletedTask;
        }

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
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
}
