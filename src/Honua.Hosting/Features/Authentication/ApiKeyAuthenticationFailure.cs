// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.AspNetCore.Authentication;

namespace Honua.Infrastructure.Authentication;

/// <summary>
/// Refuses a request that presented an API key which did not authenticate, so a rejected key is never
/// served as an anonymous caller, even on routes that allow anonymous access.
/// </summary>
public static class ApiKeyAuthenticationFailure
{
    private const string GrpcContentType = "application/grpc";
    private const string GrpcUnauthenticated = "16";
    private static readonly object FailureKey = new();

    /// <summary>Returns whether the request presented an API key that was rejected.</summary>
    /// <param name="context">The current request.</param>
    /// <returns><see langword="true"/> when a presented API key failed authentication.</returns>
    public static bool HasFailure(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Items.TryGetValue(FailureKey, out var failure) && failure is true;
    }

    /// <summary>
    /// Ends a request whose presented API key was rejected with the API-key scheme's challenge (401, or 429
    /// while the source is refused), or a gRPC <c>UNAUTHENTICATED</c> status for gRPC calls.
    /// </summary>
    /// <param name="app">The application pipeline.</param>
    /// <returns>The application pipeline.</returns>
    public static IApplicationBuilder UseApiKeyAuthenticationRejection(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            if (!HasFailure(context))
            {
                await next().ConfigureAwait(false);
                return;
            }

            if (context.Request.ContentType?.StartsWith(GrpcContentType, StringComparison.OrdinalIgnoreCase) == true)
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = GrpcContentType;
                context.Response.Headers["grpc-status"] = GrpcUnauthenticated;
                context.Response.Headers["grpc-message"] = "Unauthenticated";
                return;
            }

            await context.ChallengeAsync(AuthenticationExtensions.ApiKeyScheme).ConfigureAwait(false);
        });
    }

    internal static void Mark(HttpContext context) => context.Items[FailureKey] = true;

    // GeoServices answers its own token transport with the protocol's invalid-token response.
    internal static void Clear(HttpContext context) => context.Items.Remove(FailureKey);
}
