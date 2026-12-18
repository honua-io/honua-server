// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Startup;

// Rejects non-canonical versioned API path spellings (such as /api/v1.0/...) before routing
// so edge path rules targeting /api/v1/... cannot be bypassed via minor-version aliases.
internal sealed class CanonicalApiVersionPathStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        ArgumentNullException.ThrowIfNull(next);

        return app =>
        {
            app.Use((context, continuation) =>
            {
                if (IsNonCanonicalVersionPath(context.Request.Path.Value))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return Task.CompletedTask;
                }

                return continuation(context);
            });

            next(app);
        };
    }

    internal static bool IsNonCanonicalVersionPath(string? path)
    {
        if (string.IsNullOrEmpty(path)
            || !path.StartsWith("/api/v", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segmentStart = "/api/v".Length;
        var slashIndex = path.IndexOf('/', segmentStart);
        var segment = slashIndex < 0 ? path.AsSpan(segmentStart) : path.AsSpan(segmentStart, slashIndex - segmentStart);
        if (segment.Length < 2 || !char.IsAsciiDigit(segment[0]))
        {
            return false;
        }

        return segment.Contains('.') || segment[0] == '0';
    }
}
