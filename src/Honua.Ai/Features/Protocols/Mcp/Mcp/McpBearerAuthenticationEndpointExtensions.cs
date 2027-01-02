// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Builder;
using System.Security.Claims;
using System.Text.Json;

namespace Honua.Ai.Protocols.Mcp;

internal static class McpBearerAuthenticationEndpointExtensions
{
    private const long MaxRequestIdProbeBytes = 64 * 1024;
    private static readonly object AuthenticationFailureKey = new();
    private static readonly object ValidatedPrincipalKey = new();

    // The endpoint filter is defense in depth and is not the authority boundary.
    public static IApplicationBuilder UseMcpBearerAuthentication(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (httpContext, next) =>
        {
            if (IsMcpTransportPath(httpContext.Request.Path)
                && ApiKeyAuthenticationFailure.HasFailure(httpContext))
            {
                // A rejected API key gets an MCP 401 like a rejected bearer, never anonymous discovery.
                httpContext.Items[AuthenticationFailureKey] = true;
                await next().ConfigureAwait(false);
                return;
            }

            var bearer = ApiKeyAuthenticationFailure.InspectAuthorizationBearerHeaders(
                httpContext.Request.Headers.Authorization);
            if (!IsMcpTransportPath(httpContext.Request.Path) || !bearer.HasBearer)
            {
                await next().ConfigureAwait(false);
                return;
            }

            if (bearer.HasMalformed || bearer.HasConflict || bearer.Token is null)
            {
                httpContext.Items[AuthenticationFailureKey] = true;
                await next().ConfigureAwait(false);
                return;
            }

            var authenticationScheme = ResolveBearerAuthenticationScheme(httpContext, bearer.Token);
            if (authenticationScheme is null)
            {
                // No matching operator credential and no external authority means no
                // bearer identity. Preserve the documented anonymous discovery behavior.
                await next().ConfigureAwait(false);
                return;
            }

            var result = await httpContext.AuthenticateAsync(authenticationScheme)
                .ConfigureAwait(false);
            if (result.Succeeded && result.Principal is not null)
            {
                var trustedPrincipal = CreateTrustedBearerPrincipal(result);
                if (trustedPrincipal is not null)
                {
                    httpContext.User = trustedPrincipal;
                    AgentPrincipal.MarkRequestPrincipal(httpContext);
                    httpContext.Items[ValidatedPrincipalKey] = trustedPrincipal;
                    await next().ConfigureAwait(false);
                    return;
                }
            }

            // Defer the response to a second middleware placed inside the shared
            // audit and invalid-credential rate-limit layers, but still before
            // tenant resolution. No tenant or endpoint code can observe this request.
            httpContext.Items[AuthenticationFailureKey] = true;
            await next().ConfigureAwait(false);
        });
    }

    public static IApplicationBuilder UseMcpBearerAuthenticationRejection(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (httpContext, next) =>
        {
            if (!HasAuthenticationFailure(httpContext))
            {
                await next().ConfigureAwait(false);
                return;
            }

            httpContext.Response.StatusCode = StatusCodes.Status401Unauthorized;
            // An OAuth sign-in does not repair a refused API key, so that refusal names the key.
            var apiKeyRefused = ApiKeyAuthenticationFailure.HasFailure(httpContext)
                && !ApiKeyAuthenticationFailure.IsBearerFailure(httpContext);
            if (apiKeyRefused)
            {
                AuthenticationChallenge.AppendCredentialChallenges(httpContext);
            }
            else
            {
                McpProtectedResourceMetadataEndpointExtensions.StampChallengeOnUnauthorized(httpContext);
            }

            var requestId = await ReadRequestIdAsync(httpContext).ConfigureAwait(false);
            var error = McpFailureTrace.AddRequestId(
                apiKeyRefused ? McpErrorMapper.InvalidApiKey() : McpErrorMapper.InvalidToken(), httpContext);
            await BuildUnauthorizedResult(error, requestId).ExecuteAsync(httpContext).ConfigureAwait(false);
        });
    }

    public static bool HasAuthenticationFailure(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(AuthenticationFailureKey, out var value) && value is true;
    }

    public static async ValueTask<object?> AuthenticateBearerAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var httpContext = context.HttpContext;

        // Only engage when a bearer credential is actually presented. Absent an
        // Authorization header the anonymous handshake and the X-API-Key path are
        // untouched.
        var bearer = ApiKeyAuthenticationFailure.InspectAuthorizationBearerHeaders(
            httpContext.Request.Headers.Authorization);
        if (!bearer.HasBearer)
        {
            return await next(context).ConfigureAwait(false);
        }

        if (bearer.HasMalformed || bearer.HasConflict || bearer.Token is null)
        {
            return BuildInvalidTokenResult(httpContext);
        }

        // The application middleware already validated this exact principal before
        // tenant resolution. Tenant middleware stamps that same instance with the
        // canonical actor/effective tenant, so preserve it rather than authenticating
        // again and discarding framework-owned request-binding provenance.
        if (HasEarlyValidatedBearerPrincipal(httpContext))
        {
            return await next(context).ConfigureAwait(false);
        }

        var authenticationScheme = ResolveBearerAuthenticationScheme(httpContext, bearer.Token);
        if (authenticationScheme is null)
        {
            return await next(context).ConfigureAwait(false);
        }

        if (await TryAuthenticateBearerAsync(httpContext, authenticationScheme).ConfigureAwait(false))
        {
            return await next(context).ConfigureAwait(false);
        }

        // A presented-but-invalid token is an RFC 6750 invalid_token rejection. Answer 401
        // with the MCP-structured error envelope; the RFC 9728 WWW-Authenticate challenge is
        // stamped by the response hook the transport arms on every MCP route.
        return BuildInvalidTokenResult(httpContext);
    }

    private static async Task<bool> TryAuthenticateBearerAsync(
        HttpContext httpContext,
        string authenticationScheme)
    {
        var result = await httpContext
            .AuthenticateAsync(authenticationScheme)
            .ConfigureAwait(false);

        if (!result.Succeeded || result.Principal is null)
        {
            return false;
        }

        // Bind the validated principal to the request so the JSON-RPC handler and the
        // per-tool grant checks observe the same claim shape the X-API-Key path
        // produces.
        var trustedPrincipal = CreateTrustedBearerPrincipal(result);
        if (trustedPrincipal is null)
        {
            return false;
        }

        httpContext.User = trustedPrincipal;
        AgentPrincipal.MarkRequestPrincipal(httpContext);
        return true;
    }

    public static ValueTask<object?> RequireDiscoveryAuthenticationAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var httpContext = context.HttpContext;
        var options = httpContext.RequestServices.GetService<IOptions<McpOptions>>()?.Value;
        if (options is { RequireAuthForDiscovery: true }
            && httpContext.User.Identity?.IsAuthenticated != true)
        {
            return ValueTask.FromResult<object?>(BuildAuthenticationRequiredResult(httpContext));
        }

        return next(context);
    }

    internal static bool HasEarlyValidatedBearerPrincipal(HttpContext context) =>
        context.Items.TryGetValue(ValidatedPrincipalKey, out var principal)
        && ReferenceEquals(principal, context.User)
        && CanonicalSecurityActor.IsBearerPrincipal(context.User);

    private static string? ResolveBearerAuthenticationScheme(HttpContext context, string token)
    {
        var operatorBearer = context.RequestServices.GetService<OperatorBearerTokenService>();
        if (operatorBearer?.IsOperatorBearerCandidate(token) == true)
        {
            return OidcAuthenticationExtensions.OperatorBearerScheme;
        }

        var options = context.RequestServices
            .GetRequiredService<IOptions<OidcAuthenticationOptions>>().Value;
        return OidcProviderCatalog.HasTokenIssuer(options)
            ? OidcAuthenticationExtensions.CompositeScheme
            : null;
    }

    internal static bool IsMcpTransportPath(PathString path) =>
        path.Equals(McpEndpointExtensions.RoutePath, StringComparison.OrdinalIgnoreCase)
        || path.Equals($"{McpEndpointExtensions.RoutePath}/", StringComparison.OrdinalIgnoreCase);

    internal static ClaimsPrincipal? CreateTrustedBearerPrincipal(AuthenticateResult result)
    {
        var principal = result.Principal;
        if (principal is null)
        {
            return null;
        }

        // A policy scheme forwards to the concrete validator and preserves that
        // handler's ticket scheme. Only those framework-owned bearer schemes may
        // cross this authority boundary; no token claim can choose the scheme.
        // Policy-scheme authentication can retain the forwarding scheme on the ticket
        // ("Composite") even though the concrete JWT handler created the authenticated
        // identity as "Bearer". Use that framework-owned identity type as the concrete
        // provenance when the ticket itself is the forwarding wrapper.
        var sourceIdentity = principal.Identities.FirstOrDefault(static identity => identity.IsAuthenticated);
        var scheme = result.Ticket?.AuthenticationScheme;
        if (!string.Equals(scheme, OidcAuthenticationExtensions.JwtBearerScheme, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(scheme, OidcAuthenticationExtensions.OperatorBearerScheme, StringComparison.OrdinalIgnoreCase))
        {
            scheme = sourceIdentity?.AuthenticationType;
        }
        if (!string.Equals(scheme, OidcAuthenticationExtensions.JwtBearerScheme, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(scheme, OidcAuthenticationExtensions.OperatorBearerScheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var identity = new ClaimsIdentity(
            principal.Claims.Where(static claim =>
                !claim.Type.StartsWith("honua:", StringComparison.OrdinalIgnoreCase)
                || (IsPreservedFrameworkClaim(claim.Type)
                    && CanonicalSecurityActor.IsFrameworkOwnedClaim(claim))),
            scheme,
            sourceIdentity?.NameClaimType ?? ClaimTypes.Name,
            sourceIdentity?.RoleClaimType ?? ClaimTypes.Role);
        return new ClaimsPrincipal(identity);
    }

    private static bool IsPreservedFrameworkClaim(string claimType) =>
        string.Equals(claimType, OperatorScopeCatalog.ScopeGovernedClaimType, StringComparison.Ordinal)
        || string.Equals(claimType, OwnerIdentityScope.SubjectIssuerClaim, StringComparison.Ordinal)
        || string.Equals(claimType, OwnerIdentityScope.OwnerClaim, StringComparison.Ordinal);

    internal static IResult BuildInvalidTokenResult(HttpContext httpContext) =>
        BuildUnauthorizedResult(McpFailureTrace.AddRequestId(McpErrorMapper.InvalidToken(), httpContext));

    internal static IResult BuildAuthenticationRequiredResult(HttpContext httpContext) =>
        BuildUnauthorizedResult(McpFailureTrace.AddRequestId(McpErrorMapper.Unauthenticated(), httpContext));

    // The client's pending JSON-RPC request resolves only when its id is echoed; a batch, oversized or unreadable body answers with a null id.
    private static async ValueTask<JsonElement> ReadRequestIdAsync(HttpContext context)
    {
        var request = context.Request;
        if (!HttpMethods.IsPost(request.Method) ||
            request.ContentLength is 0 or > MaxRequestIdProbeBytes)
        {
            return McpEndpointExtensions.JsonNullId;
        }

        try
        {
            var body = await ReadBoundedBodyAsync(request.Body, context.RequestAborted).ConfigureAwait(false);
            if (body is null)
            {
                return McpEndpointExtensions.JsonNullId;
            }

            using var document = JsonDocument.Parse(body);
            return McpEndpointExtensions.ResponseIdForEarlyError(document.RootElement).Clone();
        }
        catch (Exception ex) when (ex is JsonException or IOException or BadHttpRequestException)
        {
            return McpEndpointExtensions.JsonNullId;
        }
    }

    // A chunked body declares no length, so the probe stops itself at the limit.
    private static async ValueTask<byte[]?> ReadBoundedBodyAsync(Stream body, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxRequestIdProbeBytes + 1];
        var length = 0;
        int read;
        while (length < buffer.Length &&
               (read = await body.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false)) > 0)
        {
            length += read;
        }

        return length > MaxRequestIdProbeBytes ? null : buffer[..length];
    }

    private static IResult BuildUnauthorizedResult(McpJsonRpcError error) =>
        BuildUnauthorizedResult(error, McpEndpointExtensions.JsonNullId);

    private static IResult BuildUnauthorizedResult(McpJsonRpcError error, JsonElement requestId)
    {
        var response = new McpJsonRpcResponse
        {
            Id = requestId,
            Error = error
        };

        return Results.Json(
            response,
            McpJsonContext.Default.McpJsonRpcResponse,
            statusCode: StatusCodes.Status401Unauthorized);
    }
}
