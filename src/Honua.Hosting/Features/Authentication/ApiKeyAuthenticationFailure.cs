// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Grpc.AspNetCore.Server;
using Microsoft.AspNetCore.Authentication;

namespace Honua.Infrastructure.Authentication;

// A request that presented an API key which did not authenticate is refused, never served as an anonymous caller.
internal static class ApiKeyAuthenticationFailure
{
    private const string GrpcContentType = "application/grpc";
    private const string GrpcUnauthenticated = "16";
    private static readonly object ApiKeyHeaderFailureKey = new();
    private static readonly object RefusedCredentialKey = new();

    // An endpoint that reads X-API-Key as its own credential judges that header itself; a credential refused on any
    // other transport is refused there too.
    internal static bool HasFailure(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return IsMarked(context, RefusedCredentialKey)
            || (IsMarked(context, ApiKeyHeaderFailureKey)
                && context.GetEndpoint()?.Metadata.GetMetadata<EndpointValidatesApiKeyHeader>() is null);
    }

    private static bool IsMarked(HttpContext context, object key)
        => context.Items.TryGetValue(key, out var failure) && failure is true;

    // Runs after the default scheme judged its credential; a presented key is judged even when another credential
    // authenticated, so a refused key is never masked. A key never rescues or replaces that identity, only its rejection is recorded.
    internal static IApplicationBuilder UsePresentedApiKeyCheck(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            if (!HasFailure(context) &&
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
            if (value is not null && value.TrimStart().StartsWith("ApiKey ", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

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

            await context.ChallengeAsync(AuthenticationExtensions.ApiKeyScheme).ConfigureAwait(false);
        });
    }

    internal static void Mark(HttpContext context) => context.Items[ApiKeyHeaderFailureKey] = true;

    internal static void MarkRefusedCredential(HttpContext context) => context.Items[RefusedCredentialKey] = true;

    // GeoServices answers its own token transport with the protocol's invalid-token response.
    internal static void Clear(HttpContext context)
    {
        context.Items.Remove(ApiKeyHeaderFailureKey);
        context.Items.Remove(RefusedCredentialKey);
    }
}

// An endpoint that reads the X-API-Key header as its own credential answers a value the API-key scheme refused.
internal sealed class EndpointValidatesApiKeyHeader;

// An endpoint whose protocol has its own refusal shape answers a refused API key in that shape; the request is still refused.
internal sealed class ApiKeyRefusalResponder(Func<HttpContext, Task> respond)
{
    internal Task RespondAsync(HttpContext context) => respond(context);
}
