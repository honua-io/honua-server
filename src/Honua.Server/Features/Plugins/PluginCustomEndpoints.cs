// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Configuration;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Monitoring;
using Honua.Plugins;
using Honua.Plugins.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Plugins;

// A plugin route cannot bypass the shared authorization pipeline.
public static class PluginCustomEndpoints
{
    public const string RoutePrefix = "/plugins";

    public static IEndpointRouteBuilder MapHonuaPluginEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var catalog = endpoints.ServiceProvider.GetService<PluginCatalog>();
        if (catalog is null || !catalog.Plugins.Any(p => p.ProvidesCustomEndpoint))
        {
            return endpoints;
        }

        var customEndpoints = endpoints.ServiceProvider.GetServices<ICustomEndpoint>().ToArray();
        foreach (var endpoint in customEndpoints)
        {
            var routeMethods = string.IsNullOrWhiteSpace(endpoint.Pattern)
                ? Array.Empty<string>()
                : customEndpoints
                    .Where(candidate =>
                        !string.IsNullOrWhiteSpace(candidate.Pattern) &&
                        string.Equals(
                            candidate.Pattern.TrimStart('/'),
                            endpoint.Pattern.TrimStart('/'),
                            StringComparison.OrdinalIgnoreCase))
                    .SelectMany(candidate => candidate.Methods is { Count: > 0 }
                        ? candidate.Methods
                        : Array.Empty<string>())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

            MapOne(endpoints, endpoint, routeMethods);
        }

        return endpoints;
    }

    private static void MapOne(
        IEndpointRouteBuilder endpoints,
        ICustomEndpoint endpoint,
        IReadOnlyList<string> routeMethods)
    {
        var declaredMethods = endpoint.Methods is { Count: > 0 }
            ? endpoint.Methods.ToArray()
            : throw new InvalidOperationException(
                $"Plugin custom endpoint '{endpoint.GetType().FullName}' must declare at least one HTTP method.");

        var exposesHeadFallback =
            declaredMethods.Any(HttpMethods.IsHead) &&
            !declaredMethods.Any(HttpMethods.IsGet);

        if (string.IsNullOrWhiteSpace(endpoint.Pattern))
        {
            throw new InvalidOperationException(
                $"Plugin custom endpoint '{endpoint.GetType().FullName}' must declare a non-empty route pattern.");
        }

        var pattern = $"{RoutePrefix}/{endpoint.Pattern.TrimStart('/')}";

        // Capture the singleton endpoint instance so the handler delegate is static-rooted and
        // AOT-safe (no per-request service resolution of the plugin type, no reflection).
        var builder = endpoints.MapMethods(pattern, declaredMethods, (HttpContext context, CancellationToken ct)
            => HandleAsync(endpoint, context, ct))
            .WithTags("Plugins")
            .WithMetadata(FixedRouteTemplateMetadata.Plugin)
            .WithDisplayName($"Plugin endpoint: {pattern}");

        if (endpoint.RequiresAuthorization)
        {
            builder.RequireAuthorization();
        }

        if (exposesHeadFallback)
        {
            // Keep the public endpoint's declared method metadata exact. A separate, excluded
            // method-agnostic candidate lets the selector policy route rewritten HEAD without
            // advertising or exposing synthetic GET on any method-mismatch response.
            var fallbackBuilder = endpoints.Map(
                    pattern,
                    context => InvokeFallbackAsync(endpoint, context))
                .WithDisplayName($"Internal HEAD fallback for plugin endpoint: {pattern}")
                .ExcludeFromDescription()
                .WithMetadata(new ExplicitHeadOnlyEndpointMetadata(routeMethods), FixedRouteTemplateMetadata.Plugin);

            if (endpoint.RequiresAuthorization)
            {
                fallbackBuilder.RequireAuthorization();
            }
        }
    }

    private static async Task InvokeFallbackAsync(ICustomEndpoint endpoint, HttpContext context)
    {
        var result = await HandleAsync(endpoint, context, context.RequestAborted).ConfigureAwait(false);
        await result.ExecuteAsync(context).ConfigureAwait(false);
    }

    private static async Task<IResult> HandleAsync(
        ICustomEndpoint endpoint,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        // License + kill-switch gate, enforced per request so a license change takes effect without
        // a restart. Contributed routes are Enterprise-gated like the rest of the plugin SDK.
        var options = context.RequestServices.GetService<IOptions<PluginOptions>>();
        if (options is { Value.Enabled: false })
        {
            return Results.NotFound();
        }

        if (!LicenseGate.IsEntitlementActive(context.RequestServices, FeatureCatalog.PluginSdkKey))
        {
            return Results.NotFound();
        }

        var (request, payloadTooLarge) = await TryBuildRequestAsync(context, cancellationToken).ConfigureAwait(false);
        if (payloadTooLarge)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        var response = await endpoint.HandleAsync(request!, cancellationToken).ConfigureAwait(false);
        return new PluginEndpointResult(response);
    }

    private const long DefaultMaxRequestBodyBytes = 10 * 1024 * 1024;

    private static async Task<(PluginEndpointRequest? Request, bool PayloadTooLarge)> TryBuildRequestAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var routeValues = ImmutableDictionary.CreateBuilder<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in context.Request.RouteValues)
        {
            routeValues[key] = value?.ToString();
        }

        var query = ImmutableDictionary.CreateBuilder<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in context.Request.Query)
        {
            query[key] = value.ToString();
        }

        var headers = ImmutableDictionary.CreateBuilder<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in context.Request.Headers)
        {
            headers[key] = value.ToString();
        }

        var maxBodyBytes = ResolveMaxRequestBodyBytes(context);
        var (body, payloadTooLarge) = await ReadBodyAsync(context, maxBodyBytes, cancellationToken).ConfigureAwait(false);
        if (payloadTooLarge)
        {
            return (null, true);
        }

        return (new PluginEndpointRequest(
            context.Request.Method.ToUpperInvariant(),
            context.Request.Path.Value ?? string.Empty,
            routeValues.ToImmutable(),
            query.ToImmutable(),
            headers.ToImmutable(),
            body,
            context.User?.Identity?.Name), false);
    }

    private static long ResolveMaxRequestBodyBytes(HttpContext context)
    {
        var limits = context.RequestServices.GetService<IOptions<LimitsOptions>>()?.Value;
        var configured = limits?.Edits?.MaxPayloadSize ?? 0;
        return configured > 0 ? configured : DefaultMaxRequestBodyBytes;
    }

    private static async Task<(ReadOnlyMemory<byte> Body, bool PayloadTooLarge)> ReadBodyAsync(
        HttpContext context,
        long maxBodyBytes,
        CancellationToken cancellationToken)
    {
        if (context.Request.ContentLength == 0 || !context.Request.Body.CanRead)
        {
            return (ReadOnlyMemory<byte>.Empty, false);
        }

        if (context.Request.ContentLength is > 0 and var declared && declared > maxBodyBytes)
        {
            return (ReadOnlyMemory<byte>.Empty, true);
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        long totalRead = 0;
        while (true)
        {
            var read = await context.Request.Body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBodyBytes)
            {
                return (ReadOnlyMemory<byte>.Empty, true);
            }

            buffer.Write(chunk, 0, read);
        }

        return (buffer.Length == 0 ? ReadOnlyMemory<byte>.Empty : buffer.ToArray(), false);
    }

    private sealed class PluginEndpointResult(PluginEndpointResponse response) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);

            httpContext.Response.StatusCode = response.StatusCode;
            if (!string.IsNullOrEmpty(response.ContentType))
            {
                httpContext.Response.ContentType = response.ContentType;
            }

            foreach (var (key, value) in response.Headers)
            {
                httpContext.Response.Headers[key] = value;
            }

            if (!response.Body.IsEmpty)
            {
                await httpContext.Response.Body
                    .WriteAsync(response.Body, httpContext.RequestAborted)
                    .ConfigureAwait(false);
            }
        }
    }
}
