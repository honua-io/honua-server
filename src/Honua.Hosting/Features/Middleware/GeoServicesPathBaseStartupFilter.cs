// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Honua.Infrastructure.Middleware;

internal sealed class GeoServicesPathBaseStartupFilter : IStartupFilter
{
    internal const string WebAdaptorPrefix = "/arcgis";
    private static readonly PathString PathBasePrefix = new(WebAdaptorPrefix);

    private static readonly PathString[] AllowedGeoServicesSegments =
    [
        new("/rest"),
        new("/sharing"),
        new("/tokens"),
        new("/services"),
        new("/admin/services"),
        new("/ogc"),
        new("/wfs"),
        new(WebAdaptorPrefix + "uris.xml"),
    ];

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        ArgumentNullException.ThrowIfNull(next);

        return app =>
        {
            // Scope the GeoServices web-adaptor prefix strictly to GeoServices routes so admin,
            // metrics, MCP, SCIM, and internal endpoints are never reachable under it.
            app.Use((context, continuation) =>
            {
                if (SplitGeoServicesPathBase(context.Request.Path) is { } remaining)
                {
                    var original = new OriginalPaths(context.Request.PathBase, context.Request.Path);
                    context.Request.PathBase = original.PathBase.Add(PathBasePrefix);
                    context.Request.Path = remaining;
                    return InvokeAndRestoreAsync(context, continuation, original);
                }

                return continuation(context);
            });

            next(app);
        };
    }

    private static async Task InvokeAndRestoreAsync(
        HttpContext context,
        RequestDelegate continuation,
        OriginalPaths original)
    {
        try
        {
            await continuation(context).ConfigureAwait(false);
        }
        finally
        {
            context.Request.PathBase = original.PathBase;
            context.Request.Path = original.Path;
        }
    }

    private static PathString? SplitGeoServicesPathBase(PathString path)
    {
        if (!path.StartsWithSegments(PathBasePrefix, StringComparison.OrdinalIgnoreCase, out var remaining))
        {
            return null;
        }

        if (!remaining.HasValue || remaining == "/")
        {
            return remaining;
        }

        foreach (var allowed in AllowedGeoServicesSegments)
        {
            if (remaining.StartsWithSegments(allowed, StringComparison.OrdinalIgnoreCase))
            {
                return remaining;
            }
        }

        return null;
    }

    private readonly record struct OriginalPaths(PathString PathBase, PathString Path);
}
