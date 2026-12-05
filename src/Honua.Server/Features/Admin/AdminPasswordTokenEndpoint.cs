// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

internal sealed record AuthenticatedPasswordPrincipal
{
    public required AdminAuthSessionOrigin Origin { get; init; }

    public required string ProviderKey { get; init; }

    public required AdminAuthSessionClaim[] Claims { get; init; }

    public required OperatorBearerBinding BearerBinding { get; init; }

    public LocalCredentialBinding? LocalCredential { get; init; }
}

internal sealed record PasswordSignInOutcome(
    AuthenticatedPasswordPrincipal? Principal = null,
    IResult? Failure = null);

internal sealed class AdminPasswordAuthenticator(
    ApiKeyAuthenticationDependencies dependencies,
    ILogger<AdminAuthEndpoints.AdminAuthEndpointsLog> logger)
{
    internal Task<ApiKeyValidation> ValidateAsync(HttpContext context, string password) =>
        ApiKeyAuthenticationHandler.ValidateAdminPasswordAsync(
            new AdminPasswordAttempt(password, OidcAuthenticationExtensions.AdminSessionScheme, ClientConnection.From(context)),
            dependencies, logger, context.RequestAborted);

    internal static bool IsBuiltInAdminUsername(string? username) =>
        string.IsNullOrWhiteSpace(username) || username.Trim().Equals("admin", StringComparison.OrdinalIgnoreCase);

    internal async Task<PasswordSignInOutcome> AuthenticateAsync(
        HttpContext context,
        AdminPasswordSignInRequest request)
    {
        return IsBuiltInAdminUsername(request.Username)
            ? await AuthenticateBuiltInAdminAsync(context, request.Password!).ConfigureAwait(false)
            : await AuthenticateLocalUserAsync(context, request.Username!, request.Password!).ConfigureAwait(false);
    }

    private async Task<PasswordSignInOutcome> AuthenticateBuiltInAdminAsync(HttpContext context, string password)
    {
        var validation = await ValidateAsync(context, password).ConfigureAwait(false);
        if (validation.Success?.Principal is not { } principal)
        {
            return new PasswordSignInOutcome(Failure: Reject(context, validation));
        }

        return new PasswordSignInOutcome(Principal: new AuthenticatedPasswordPrincipal
        {
            Origin = AdminAuthSessionOrigin.Builtin,
            ProviderKey = "builtin",
            Claims = CreateClaims(principal),
            BearerBinding = new OperatorBearerBinding(
                AdminPasswordVersion: PortalCredentialSourceVersion.ForAdminPassword(password)),
        });
    }

    private static async Task<PasswordSignInOutcome> AuthenticateLocalUserAsync(
        HttpContext context,
        string username,
        string password)
    {
        var store = context.RequestServices.GetService<ILocalUserStore>();
        if (store is null)
        {
            return new PasswordSignInOutcome(Failure: TypedResults.Unauthorized());
        }

        var credential = await store
            .FindLocalUserWithPasswordAsync(username.Trim(), context.RequestAborted)
            .ConfigureAwait(false);
        if (credential is null || !credential.User.IsActive || !LocalUserPasswordHasher.Verify(password, credential.PasswordHash))
        {
            return new PasswordSignInOutcome(Failure: TypedResults.Unauthorized());
        }

        var localBinding = new LocalCredentialBinding(
            credential.User.UserId,
            PortalCredentialSourceVersion.ForAdminPassword(credential.PasswordHash));
        return new PasswordSignInOutcome(Principal: new AuthenticatedPasswordPrincipal
        {
            Origin = AdminAuthSessionOrigin.Local,
            ProviderKey = "local",
            Claims = CreateLocalUserClaims(credential.User),
            BearerBinding = new OperatorBearerBinding(LocalCredential: localBinding),
            LocalCredential = localBinding,
        });
    }

    internal static AdminAuthSessionClaim[] CreateLocalUserClaims(ManagedUser user)
    {
        var claims = new List<AdminAuthSessionClaim>
        {
            new() { Type = ClaimTypes.NameIdentifier, Value = user.UserId },
            new() { Type = ClaimTypes.Name, Value = user.DisplayName },
            new() { Type = "auth_method", Value = "local_password" },
        };

        if (!string.IsNullOrWhiteSpace(user.Email))
        {
            claims.Add(new AdminAuthSessionClaim { Type = ClaimTypes.Email, Value = user.Email });
        }

        foreach (var role in user.Roles.Where(static r => !string.IsNullOrWhiteSpace(r)))
        {
            claims.Add(new AdminAuthSessionClaim { Type = ClaimTypes.Role, Value = role.Trim() });
        }

        return claims.ToArray();
    }

    internal static IResult Reject(HttpContext context, ApiKeyValidation validation) => validation.Rejection switch
    {
        ApiKeyRejection.SourceRefused => TooManyAttemptsResponse.Create(context, validation.RetryAfter ?? TimeSpan.Zero),
        ApiKeyRejection.AdminPasswordUnavailable or ApiKeyRejection.CredentialStoreUnavailable
            => StandardErrorHelpers.CreateServiceUnavailable(context, "Administrator sign-in is unavailable."),
        _ => TypedResults.Unauthorized(),
    };

    internal static AdminAuthSessionClaim[] CreateClaims(ClaimsPrincipal principal) =>
        principal.Claims.Select(claim => new AdminAuthSessionClaim
        {
            Type = claim.Type,
            Value = claim.Value
        }).Append(new AdminAuthSessionClaim
        {
            Type = ClaimTypes.NameIdentifier,
            Value = ApiKeyAuthenticationHandler.BootstrapAdminActorId.ToString()
        }).ToArray();
}

internal sealed class AdminPasswordTokenEndpoint(
    AdminPasswordAuthenticator authenticator,
    OperatorBearerTokenService bearerTokenService,
    IConfiguration configuration)
{
    internal async Task<IResult> HandleAsync(HttpContext context, AdminPasswordSignInRequest request)
    {
        context.Response.Headers.CacheControl = "no-store";
        var runtimeCorsStore = context.RequestServices.GetService<IRuntimeCorsSettingsStore>();
        if (!CorsConfiguration.IsExplicitOriginAllowed(configuration, runtimeCorsStore, context.Request.Headers.Origin.ToString())
            || context.Request.Cookies.ContainsKey(AdminAuthSessionStore.AuthSessionCookieName)
            || string.IsNullOrEmpty(request.Password) || request.Password.Length > 1024)
        {
            return TypedResults.BadRequest();
        }

        var signIn = await authenticator.AuthenticateAsync(context, request).ConfigureAwait(false);
        if (signIn.Failure is not null)
        {
            return signIn.Failure;
        }

        var issuance = bearerTokenService.Issue(
            signIn.Principal!.Claims,
            DateTimeOffset.UtcNow.AddMinutes(30),
            signIn.Principal.BearerBinding);
        if (issuance is null)
        {
            return StandardErrorHelpers.CreateServiceUnavailable(context,
                "Operator bearer issuance is not configured on this server.");
        }

        return TypedResults.Ok(AdminAuthEndpoints.CreateOperatorBearerResponse(issuance));
    }
}
