// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Microsoft.Extensions.Options;

namespace Honua.Ai.Protocols.Mcp;

// The metadata route is omitted unless Oidc:McpAuthorizationProviders names a configured provider, because an empty authorization_servers array would be a false claim.
// It is public even when Mcp:RequireAuthForDiscovery is on: a client reads it to learn where to sign in (RFC 9728).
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
        var authorizationServers = OidcProviderCatalog.GetMcpAuthorizationServers(options);
        if (authorizationServers.Count == 0)
        {
            LogWhenSignInIsNotAdvertised(endpoints.ServiceProvider, options);
            return endpoints;
        }

        endpoints.MapGet(McpProtectedResourceMetadata.RoutePath,
                (HttpContext context) => HandleGet(context, authorizationServers))
            .AllowAnonymous()
            .WithDisplayName("MCP Protected Resource Metadata")
            .WithName("McpProtectedResourceMetadata")
            .WithSummary("OAuth 2.0 Protected Resource Metadata (RFC 9728) for the /mcp resource.")
            .WithDescription("Publishes the resource identifier and the issuer identifiers of the authorization servers that guard POST /mcp, taken from the configured OIDC providers that are listed in Oidc:McpAuthorizationProviders. Mapped only when that list names a configured provider.")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithTags("Mcp");

        return endpoints;
    }

    private static void LogWhenSignInIsNotAdvertised(IServiceProvider services, OidcAuthenticationOptions options)
    {
        if (options.Enabled
            && services.GetService<ILoggerFactory>()?.CreateLogger("Honua.Ai.Protocols.Mcp.McpProtectedResourceMetadata") is { } logger)
        {
            McpLog.SignInNotAdvertised(logger);
        }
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
        if (OidcProviderCatalog.GetMcpAuthorizationServers(options).Count == 0)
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
