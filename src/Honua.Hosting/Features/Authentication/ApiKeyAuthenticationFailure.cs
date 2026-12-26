// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Grpc.AspNetCore.Server;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Primitives;

namespace Honua.Infrastructure.Authentication;

// A request that presented an API key which did not authenticate is refused, never served as an anonymous caller.
internal static class ApiKeyAuthenticationFailure
{
    private const string GrpcContentType = "application/grpc";
    private const string GrpcUnauthenticated = "16";
    private const string ApiKeySchemeName = "ApiKey";
    private const string BearerSchemeName = "Bearer";
    internal const string BasicSchemePrefix = "Basic ";
    private static readonly object ApiKeyHeaderFailureKey = new();
    private static readonly object RefusedCredentialKey = new();
    private static readonly object BearerFailureKey = new();
    private static readonly object RefusedBearerCredentialKey = new();

    // An endpoint that reads X-API-Key as its own credential judges that header itself; a credential refused on any
    // other transport is refused there too.
    internal static bool HasFailure(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return IsMarked(context, RefusedCredentialKey)
            || IsMarked(context, RefusedBearerCredentialKey)
            || IsMarked(context, BearerFailureKey)
            || (IsMarked(context, ApiKeyHeaderFailureKey)
                && context.GetEndpoint()?.Metadata.GetMetadata<EndpointValidatesApiKeyHeader>() is null);
    }

    internal static bool IsBearerFailure(HttpContext context)
        => (IsMarked(context, BearerFailureKey) || IsMarked(context, RefusedBearerCredentialKey))
            && !IsMarked(context, RefusedCredentialKey)
            && !IsMarked(context, ApiKeyHeaderFailureKey);

    private static bool IsMarked(HttpContext context, object key)
        => context.Items.TryGetValue(key, out var failure) && failure is true;

    // Runs after the default scheme judged its credential; a presented key is judged even when another credential
    // authenticated, so a refused key is never masked. A key never rescues or replaces that identity, only its rejection is recorded.
    internal static IApplicationBuilder UsePresentedApiKeyCheck(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            if (!IsMarked(context, RefusedCredentialKey) &&
                !IsMarked(context, ApiKeyHeaderFailureKey) &&
                !ScopedJobAuthentication.HasCandidate(context) &&
                HasPresentedApiKey(context.Request))
            {
                // The API-key handler records its own rejection; its result is otherwise discarded.
                await context.AuthenticateAsync(AuthenticationExtensions.ApiKeyScheme).ConfigureAwait(false);
            }

            await next().ConfigureAwait(false);
        });
    }

    internal static bool HasPresentedApiKey(HttpRequest request)
    {
        if (request.Headers.ContainsKey(AuthenticationChallenge.ApiKeyHeader))
        {
            return true;
        }

        foreach (var value in request.Headers.Authorization)
        {
            if (value is not null && IsAuthorizationApiKeyScheme(value))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsAuthorizationApiKeyScheme(string value)
    {
        var trimmed = value.TrimStart();
        return trimmed.StartsWith(ApiKeySchemeName, StringComparison.OrdinalIgnoreCase)
            && (trimmed.Length == ApiKeySchemeName.Length || char.IsWhiteSpace(trimmed[ApiKeySchemeName.Length]));
    }

    // The key of an "Authorization: ApiKey" value, or null when the value uses another scheme or names no key.
    internal static string? ReadAuthorizationSchemeApiKey(string? value)
    {
        if (value is null || !IsAuthorizationApiKeyScheme(value))
        {
            return null;
        }

        var apiKey = value.TrimStart()[ApiKeySchemeName.Length..].Trim();
        return apiKey.Length == 0 ? null : apiKey;
    }

    // The password of an "Authorization: Basic" value, or null when the value uses another scheme or is malformed.
    internal static string? ReadBasicAuthorizationPassword(string? value)
    {
        if (value is null || !value.StartsWith(BasicSchemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        byte[] decodedBytes;
        try
        {
            decodedBytes = Convert.FromBase64String(value[BasicSchemePrefix.Length..].Trim());
        }
        catch (FormatException)
        {
            return null;
        }

        var decoded = Encoding.UTF8.GetString(decodedBytes);
        var separatorIndex = decoded.IndexOf(':');
        var password = separatorIndex < 0 ? string.Empty : decoded[(separatorIndex + 1)..];
        return string.IsNullOrWhiteSpace(password) ? null : password;
    }

    internal static bool IsAuthorizationBearerScheme(string value)
    {
        var trimmed = value.TrimStart();
        return trimmed.StartsWith(BearerSchemeName, StringComparison.OrdinalIgnoreCase)
            && (trimmed.Length == BearerSchemeName.Length || char.IsWhiteSpace(trimmed[BearerSchemeName.Length]));
    }

    internal static bool HasAuthorizationBearerHeader(HttpRequest request)
    {
        foreach (var value in request.Headers.Authorization)
        {
            if (value is not null && IsAuthorizationBearerScheme(value))
            {
                return true;
            }
        }

        return false;
    }

    internal static AuthorizationBearerInspection InspectAuthorizationBearerHeaders(StringValues values)
    {
        var hasBearer = false;
        string? token = null;

        foreach (var value in values)
        {
            if (value is null || !IsAuthorizationBearerScheme(value))
            {
                continue;
            }

            hasBearer = true;
            var trimmed = value.TrimStart();
            var candidate = trimmed[BearerSchemeName.Length..].Trim();
            if (candidate.Length == 0)
            {
                return new AuthorizationBearerInspection(HasBearer: true, Token: null, HasMalformed: true, HasConflict: false);
            }

            if (token is not null && !string.Equals(token, candidate, StringComparison.Ordinal))
            {
                return new AuthorizationBearerInspection(HasBearer: true, Token: null, HasMalformed: false, HasConflict: true);
            }

            token = candidate;
        }

        return new AuthorizationBearerInspection(hasBearer, token, HasMalformed: false, HasConflict: false);
    }

    internal static bool IsBearerAuthenticated(HttpContext context)
    {
        var user = context.User;
        if (user.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        var authType = user.Identity.AuthenticationType;
        if (string.Equals(authType, OidcAuthenticationExtensions.JwtBearerScheme, StringComparison.OrdinalIgnoreCase)
            || string.Equals(authType, OidcAuthenticationExtensions.OperatorBearerScheme, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return user.Claims.Any(static claim =>
            string.Equals(claim.Type, CanonicalSecurityActor.AuthenticationSchemeClaim, StringComparison.Ordinal)
            && CanonicalSecurityActor.IsFrameworkOwnedClaim(claim)
            && (string.Equals(claim.Value, OidcAuthenticationExtensions.JwtBearerScheme, StringComparison.OrdinalIgnoreCase)
                || string.Equals(claim.Value, OidcAuthenticationExtensions.OperatorBearerScheme, StringComparison.OrdinalIgnoreCase)));
    }

    // Endpoints that authenticate Authorization: Bearer (or token operands) against their own
    // static/OAuth2/MCP credential contract judge those tokens themselves rather than through the
    // shared OIDC/OperatorBearer/PortalToken refusal middleware.
    internal static bool IsEndpointOwnedBearerPath(PathString path)
        => path.StartsWithSegments("/sharing/rest/oauth2", StringComparison.OrdinalIgnoreCase)
           || path.StartsWithSegments("/scim/v2", StringComparison.OrdinalIgnoreCase)
           || path.StartsWithSegments("/internal/control-plane", StringComparison.OrdinalIgnoreCase)
           || path.StartsWithSegments("/api/v1/cloud-demo/reset", StringComparison.OrdinalIgnoreCase)
           || path.StartsWithSegments("/mcp", StringComparison.OrdinalIgnoreCase);

    internal static IApplicationBuilder UseApiKeyAuthenticationRejection(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            if (!HasFailure(context))
            {
                await next().ConfigureAwait(false);
                return;
            }

            if (context.GetEndpoint()?.Metadata.GetMetadata<ApiKeyRefusalResponder>() is { } responder)
            {
                await responder.RespondAsync(context).ConfigureAwait(false);
                return;
            }

            if (context.GetEndpoint()?.Metadata.GetMetadata<GrpcMethodMetadata>() is not null &&
                context.Request.ContentType?.StartsWith(GrpcContentType, StringComparison.OrdinalIgnoreCase) == true)
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = GrpcContentType;
                context.Response.Headers["grpc-status"] = GrpcUnauthenticated;
                context.Response.Headers["grpc-message"] = "Unauthenticated";
                return;
            }

            if (IsBearerFailure(context))
            {
                AuthenticationChallenge.AppendUniqueChallenge(context, "Bearer");
                await StandardErrorResponseFormatter.WriteErrorAsync(
                    context,
                    StandardErrorResponse.Unauthorized("The supplied bearer token is invalid or expired.")).ConfigureAwait(false);
                return;
            }

            await context.ChallengeAsync(AuthenticationExtensions.ApiKeyScheme).ConfigureAwait(false);
        });
    }

    internal static void Mark(HttpContext context) => context.Items[ApiKeyHeaderFailureKey] = true;

    internal static void MarkRefusedCredential(HttpContext context) => context.Items[RefusedCredentialKey] = true;

    internal static void MarkBearerFailure(HttpContext context) => context.Items[BearerFailureKey] = true;

    internal static void MarkRefusedBearerCredential(HttpContext context) => context.Items[RefusedBearerCredentialKey] = true;

    internal static void ClearBearerFailure(HttpContext context) => context.Items.Remove(BearerFailureKey);

    // GeoServices answers its own token transport with the protocol's invalid-token response.
    internal static void Clear(HttpContext context)
    {
        context.Items.Remove(ApiKeyHeaderFailureKey);
        context.Items.Remove(RefusedCredentialKey);
        context.Items.Remove(BearerFailureKey);
        context.Items.Remove(RefusedBearerCredentialKey);
    }
}

// An endpoint that reads the X-API-Key header as its own credential answers a value the API-key scheme refused.
internal sealed class EndpointValidatesApiKeyHeader;

// An endpoint whose protocol has its own refusal shape answers a refused API key in that shape; the request is still refused.
internal sealed class ApiKeyRefusalResponder(Func<HttpContext, Task> respond)
{
    internal Task RespondAsync(HttpContext context) => respond(context);
}

internal readonly record struct AuthorizationBearerInspection(
    bool HasBearer,
    string? Token,
    bool HasMalformed,
    bool HasConflict);
