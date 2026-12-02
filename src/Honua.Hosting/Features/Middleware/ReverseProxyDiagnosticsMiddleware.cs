// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Helpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Infrastructure.Middleware;

// Passive diagnostic middleware: inspects forwarded proxy headers against effective scheme and
// BaseUrlResolver output after UseForwardedHeaders without altering trust or request state.
internal sealed class ReverseProxyDiagnosticsMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context, ReverseProxyDiagnosticsTracker tracker)
    {
        tracker.ObserveRequest(context);
        return next(context);
    }
}

internal static class ReverseProxyDiagnosticsExtensions
{
    public static IServiceCollection AddReverseProxyDiagnostics(this IServiceCollection services)
    {
        services.TryAddSingleton<ReverseProxyDiagnosticsTracker>();
        services.AddHostedService<ReverseProxyDiagnosticsStartupCheck>();
        return services;
    }

    public static IApplicationBuilder UseReverseProxyDiagnostics(this IApplicationBuilder app)
        => app.UseMiddleware<ReverseProxyDiagnosticsMiddleware>();
}
