// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Identity.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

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

    internal static async Task<(AdminAuthSessionClaim[]? Claims, string? PasswordVersionMarker)> ValidateLocalUserAsync(
        HttpContext context,
        string username,
        string password)
    {
        var store = context.RequestServices.GetService<ILocalUserStore>();
        if (store is null)
        {
            return (null, null);
        }

        var credential = await store.FindLocalUserWithPasswordAsync(username.Trim(), context.RequestAborted).ConfigureAwait(false);
        if (credential is null || !credential.User.IsActive || !LocalUserPasswordHasher.Verify(password, credential.PasswordHash))
        {
            return (null, null);
        }

        return (CreateLocalUserClaims(credential.User), PortalCredentialSourceVersion.ForAdminPassword(credential.PasswordHash));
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

        var hasAdminRole = false;
        foreach (var role in user.Roles)
        {
            if (string.IsNullOrWhiteSpace(role))
            {
                continue;
            }

            var trimmed = role.Trim();
            claims.Add(new AdminAuthSessionClaim { Type = ClaimTypes.Role, Value = trimmed });
            if (trimmed.Equals("admin", StringComparison.OrdinalIgnoreCase))
            {
                hasAdminRole = true;
            }
        }

        if (hasAdminRole)
        {
            claims.Add(new AdminAuthSessionClaim
            {
                Type = AdminApiKeyPermission.PermissionClaimType,
                Value = "admin:*"
            });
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
        var runtimeCorsStore = context.RequestServices.GetService<Honua.Core.Features.Admin.Abstractions.IRuntimeCorsSettingsStore>();
        if (!CorsConfiguration.IsExplicitOriginAllowed(configuration, runtimeCorsStore, context.Request.Headers.Origin.ToString())
            || context.Request.Cookies.ContainsKey(AdminAuthSessionStore.AuthSessionCookieName)
            || string.IsNullOrEmpty(request.Password) || request.Password.Length > 1024)
        {
            return TypedResults.BadRequest();
        }

        AdminAuthSessionClaim[] claims;
        OperatorBearerBinding binding;
        if (AdminPasswordAuthenticator.IsBuiltInAdminUsername(request.Username))
        {
            var validation = await authenticator.ValidateAsync(context, request.Password).ConfigureAwait(false);
            if (validation.Success?.Principal is not { } principal)
            {
                return AdminPasswordAuthenticator.Reject(context, validation);
            }

            claims = AdminPasswordAuthenticator.CreateClaims(principal);
            binding = new OperatorBearerBinding(AdminPasswordVersion: PortalCredentialSourceVersion.ForAdminPassword(request.Password));
        }
        else
        {
            var (localClaims, _) = await AdminPasswordAuthenticator.ValidateLocalUserAsync(
                context, request.Username!, request.Password).ConfigureAwait(false);
            if (localClaims is null)
            {
                return TypedResults.Unauthorized();
            }

            claims = localClaims;
            binding = new OperatorBearerBinding();
        }

        var issuance = bearerTokenService.Issue(claims, DateTimeOffset.UtcNow.AddMinutes(30), binding);
        if (issuance is null)
        {
            return StandardErrorHelpers.CreateServiceUnavailable(context,
                "Operator bearer issuance is not configured on this server.");
        }

        return TypedResults.Ok(AdminAuthEndpoints.CreateOperatorBearerResponse(issuance));
    }
}
