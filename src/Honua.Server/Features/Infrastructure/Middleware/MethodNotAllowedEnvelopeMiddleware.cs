// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Models;

namespace Honua.Infrastructure.Middleware;

// WFS and the admin API map no unmatched-route fallback, so routing answers a wrong method on
// them with a bare 405. This writes the surface's error document (an OWS exception report for
// WFS, problem details for admin) and keeps the Allow header routing set.
internal sealed class MethodNotAllowedEnvelopeMiddleware(RequestDelegate next)
{
    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));

    public async Task InvokeAsync(HttpContext context)
    {
        await _next(context).ConfigureAwait(false);

        var response = context.Response;
        if (response.StatusCode != StatusCodes.Status405MethodNotAllowed
            || response.HasStarted
            || response.ContentLength is > 0
            || !string.IsNullOrEmpty(response.ContentType)
            || !IsEnvelopedSurface(context.Request.Path))
        {
            return;
        }

        var allowed = response.Headers.Allow.ToString();
        var detail = string.IsNullOrEmpty(allowed)
            ? $"{context.Request.Method} is not supported on '{context.Request.Path}'."
            : $"{context.Request.Method} is not supported on '{context.Request.Path}'. Allowed: {allowed}.";
        var errorResponse = new StandardErrorResponse(StatusCodes.Status405MethodNotAllowed, "Method Not Allowed", detail);
        await StandardErrorResponseFormatter.WriteErrorAsync(context, errorResponse).ConfigureAwait(false);
    }

    private static bool IsEnvelopedSurface(PathString path)
        => ProtocolRequestClassifier.IsWfs(path) || ProtocolRequestClassifier.IsAdmin(path);
}

internal static class MethodNotAllowedEnvelopeMiddlewareExtensions
{
    public static IApplicationBuilder UseMethodNotAllowedEnvelope(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<MethodNotAllowedEnvelopeMiddleware>();
    }
}
