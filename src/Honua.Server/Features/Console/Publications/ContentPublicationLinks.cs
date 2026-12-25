// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Publishing.Content.Domain;
using Honua.Infrastructure.Authentication;

namespace Honua.Server.Features.Console.Publications;

// A management answer describes every public link by its state and expiry.
// The id of a link without a token is part of a full administrator's view.
internal static class ContentPublicationLinks
{
    public static ContentPublicationListResponse ForCaller(HttpContext context, ContentPublicationListResponse page)
        => page with { Items = [.. page.Items.Select(detail => ForCaller(context, detail))] };

    public static ContentPublicationDetail ForCaller(HttpContext context, ContentPublicationDetail detail)
        => detail with
        {
            Route = ForCaller(context, detail.Route),
            Versions = [.. detail.Versions.Select(version => ForCaller(context, version))],
        };

    public static ContentPublicationRouteState ForCaller(HttpContext context, ContentPublicationRouteState route)
        => route with { Policy = PolicyForCaller(context, route.Policy) };

    public static ContentPublicationVersion ForCaller(HttpContext context, ContentPublicationVersion version)
        => version with { Policy = PolicyForCaller(context, version.Policy) };

    private static ContentPublicationPolicy PolicyForCaller(HttpContext context, ContentPublicationPolicy stored)
    {
        var policy = ContentPublicationPolicyNormalizer.Normalize(stored);
        var showsEveryId = AdminDataReadAuthority.CoversEveryLayer(context);
        return policy with
        {
            PublicLink = policy.PublicLink with
            {
                Links = [.. policy.PublicLink.Links.Select(link => link with
                {
                    LinkId = showsEveryId || link.TokenHash is { Length: > 0 } ? link.LinkId : null,
                    TokenHash = null,
                })],
            },
        };
    }
}
