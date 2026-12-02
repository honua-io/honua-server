// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Microsoft.Extensions.Options;

namespace Honua.Ai.Protocols.Mcp;

// The metadata route is omitted when no authorization server is configured, because an empty authorization_servers array would be a false claim.
internal static class McpProtectedResourceMetadataEndpointExtensions
{
    private const string ChallengeScheme = "Bearer";

    public static IEndpointRouteBuilder MapMcpProtectedResourceMetadata(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var mcpOptions = endpoints.ServiceProvider.GetService<IOptions<McpOptions>>()?.Value;
        if (mcpOptions is { Enabled: false })
        {
            return endpoints;
        }

        var options = endpoints.ServiceProvider.GetRequiredService<IOptions<OidcAuthenticationOptions>>().Value;
        var authorizationServers = McpProtectedResourceMetadata.ResolveAuthorizationServers(options);
        if (authorizationServers.Count == 0)
        {
            return endpoints;
        }

        endpoints.MapGet(McpProtectedResourceMetadata.RoutePath,
                (HttpContext context) => HandleGet(context, authorizationServers))
            .AddEndpointFilter(McpBearerAuthenticationEndpointExtensions.AuthenticateBearerAsync)
            .AllowAnonymous()
            .WithDisplayName("MCP Protected Resource Metadata")
            .WithName("McpProtectedResourceMetadata")
            .WithSummary("OAuth 2.0 Protected Resource Metadata (RFC 9728) for the /mcp resource.")
            .WithDescription("Publishes the resource identifier and the issuer identifiers of the authorization servers that guard POST /mcp, derived from the host's OIDC authority configuration. Mapped only when an authorization server is configured.")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithTags("Mcp");

        return endpoints;
    }

    public static void StampChallengeOnUnauthorized(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.Response.OnStarting(static state =>
        {
            var httpContext = (HttpContext)state;
            if (httpContext.Response.StatusCode == StatusCodes.Status401Unauthorized
                && TryBuildChallenge(httpContext, out var challenge))
            {
                httpContext.Response.Headers.Append("WWW-Authenticate", challenge);
            }

            return Task.CompletedTask;
        }, context);
    }

    internal static bool TryBuildChallenge(HttpContext context, out string challenge)
    {
        ArgumentNullException.ThrowIfNull(context);
        challenge = string.Empty;

        var options = context.RequestServices.GetRequiredService<IOptions<OidcAuthenticationOptions>>().Value;
        if (McpProtectedResourceMetadata.ResolveAuthorizationServers(options).Count == 0)
        {
            return false;
        }

        if (!McpProtectedResourceMetadata.TryResolveResourceIdentifier(context, out var resource))
        {
            return false;
        }

        var metadataUrl = McpProtectedResourceMetadata.BuildMetadataUrl(resource);
        challenge = $"{ChallengeScheme} resource_metadata=\"{metadataUrl}\"";
        return true;
    }

    private static IResult HandleGet(HttpContext context, IReadOnlyList<string> authorizationServers)
    {
        var mcpOptions = context.RequestServices.GetService<IOptions<McpOptions>>()?.Value;
        if (mcpOptions is { RequireAuthForDiscovery: true }
            && context.User.Identity?.IsAuthenticated != true)
        {
            StampChallengeOnUnauthorized(context);
            return Results.Unauthorized();
        }

        if (!McpProtectedResourceMetadata.TryResolveResourceIdentifier(context, out var resource))
        {
            return Results.NotFound();
        }

        var document = new McpProtectedResourceMetadataDocument
        {
            Resource = resource.AbsoluteUri,
            AuthorizationServers = authorizationServers,
            BearerMethodsSupported = McpProtectedResourceMetadata.BearerMethodsSupported,
            ScopesSupported = McpProtectedResourceMetadata.ScopesSupported,
            ResourceName = McpProtectedResourceMetadata.ResourceName
        };

        return Results.Json(
            document,
            McpProtectedResourceMetadataJsonContext.Default.McpProtectedResourceMetadataDocument);
    }
}
