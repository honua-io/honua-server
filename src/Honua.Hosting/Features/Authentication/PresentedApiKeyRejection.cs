// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.AspNetCore.Authentication;

namespace Honua.Infrastructure.Authentication;

// Refuses a request whose explicitly presented API key did not authenticate, as an invalid bearer token is
// refused, so a revoked or unknown key is never treated as no key on routes that allow anonymous callers.
public static class PresentedApiKeyRejection
{
    private static readonly object RejectedKey = new();

    // The request presented an API key that did not authenticate and no other credential did. An endpoint that
    // reads its own credential from the API-key header (a job callback credential) judges that header itself.
    private static bool HasRejection(HttpContext context)
        => context.Items.TryGetValue(RejectedKey, out var rejected)
            && rejected is true
            && context.User.Identity?.IsAuthenticated != true
            && context.GetEndpoint()?.Metadata.GetMetadata<OwnApiKeyHeaderCredential>() is null;

    public static TBuilder ValidatesOwnApiKeyHeaderCredential<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(new OwnApiKeyHeaderCredential());
    }

    public static IApplicationBuilder UsePresentedApiKeyRejection(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (context, next) =>
        {
            if (!HasRejection(context))
            {
                await next().ConfigureAwait(false);
                return;
            }

            await context.ChallengeAsync(AuthenticationExtensions.ApiKeyScheme).ConfigureAwait(false);
        });
    }

    internal static void MarkRejected(HttpContext context) => context.Items[RejectedKey] = true;

    private sealed class OwnApiKeyHeaderCredential;
}
