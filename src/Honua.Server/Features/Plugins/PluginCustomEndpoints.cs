// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Reflection;
using Honua.Core.Configuration;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Monitoring;
using Honua.Plugins;
using Honua.Plugins.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Plugins;

internal sealed class PluginEndpointRuntimeState
{
    public PluginCircuitBreaker CircuitBreaker { get; } = new();

    public TimeSpan RequestTimeout { get; init; } = PluginCustomEndpoints.DefaultEndpointTimeout;
}

// A plugin route cannot bypass the shared authorization pipeline.
public static class PluginCustomEndpoints
{
    public const string RoutePrefix = "/plugins";
    internal static readonly TimeSpan DefaultEndpointTimeout = TimeSpan.FromSeconds(30);
    private const string CustomEndpointExtensionPoint = "endpoint";
    private const long DefaultMaxRequestBodyBytes = 10 * 1024 * 1024;

    private static readonly FrozenSet<string> SensitiveRequestHeaders = new[]
    {
        "Authorization",
        "Proxy-Authorization",
        "Cookie",
        "X-Api-Key",
        "X-Honua-Token",
        "X-Forwarded-Client-Cert",
        "X-Honua-Forwarded-Client-Cert",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> BlockedResponseHeaders = new[]
    {
        "Set-Cookie",
        "Strict-Transport-Security",
        "Content-Security-Policy",
        "Content-Security-Policy-Report-Only",
        "X-Content-Type-Options",
        "X-Frame-Options",
        "Access-Control-Allow-Origin",
        "Access-Control-Allow-Credentials",
        "Access-Control-Expose-Headers",
        "Access-Control-Allow-Headers",
        "Access-Control-Allow-Methods",
        "Transfer-Encoding",
        "Content-Length",
        "Connection",
        "Keep-Alive",
        "Upgrade",
        "TE",
        "Trailer",
        "Proxy-Authenticate",
        "WWW-Authenticate",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static IEndpointRouteBuilder MapHonuaPluginEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var catalog = endpoints.ServiceProvider.GetService<PluginCatalog>();
        if (catalog is null || !catalog.Plugins.Any(p => p.ProvidesCustomEndpoint))
        {
            return endpoints;
        }

        var runtimeState = endpoints.ServiceProvider.GetService<PluginEndpointRuntimeState>()
            ?? new PluginEndpointRuntimeState();
        var customEndpoints = endpoints.ServiceProvider.GetServices<ICustomEndpoint>().ToArray();
        var declaredRoutes = new HashSet<(string Pattern, string Method)>();
        foreach (var endpoint in customEndpoints)
        {
            var normalizedPattern = ValidateAndNormalizePattern(endpoint);
            var routeMethods = CollectRouteMethods(customEndpoints, normalizedPattern);
            ValidateUniqueRouteMethods(endpoint, normalizedPattern, declaredRoutes);
            MapOne(endpoints, new MappedPluginEndpoint
            {
                Endpoint = endpoint,
                NormalizedPattern = normalizedPattern,
                RouteMethods = routeMethods,
                RuntimeState = runtimeState,
            });
        }

        return endpoints;
    }

    private static string[] CollectRouteMethods(ICustomEndpoint[] customEndpoints, string normalizedPattern)
        => customEndpoints
            .Where(candidate =>
                !string.IsNullOrWhiteSpace(candidate.Pattern) &&
                string.Equals(
                    candidate.Pattern.TrimStart('/'),
                    normalizedPattern,
                    StringComparison.OrdinalIgnoreCase))
            .SelectMany(candidate => candidate.Methods is { Count: > 0 }
                ? candidate.Methods
                : Array.Empty<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string ValidateAndNormalizePattern(ICustomEndpoint endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint.Pattern))
        {
            throw new InvalidOperationException(
                $"Plugin custom endpoint '{endpoint.GetType().FullName}' must declare a non-empty route pattern.");
        }

        var normalized = endpoint.Pattern.TrimStart('/');
        if (string.IsNullOrWhiteSpace(normalized) ||
            normalized.IndexOfAny(['?', '#', '\\', '\r', '\n', '\0']) >= 0 ||
            normalized.Split('/').Any(static segment => segment == ".."))
        {
            throw new InvalidOperationException(
                $"Plugin custom endpoint '{endpoint.GetType().FullName}' declares an invalid route pattern '{endpoint.Pattern}'.");
        }

        return normalized;
    }

    private static void ValidateUniqueRouteMethods(
        ICustomEndpoint endpoint,
        string normalizedPattern,
        HashSet<(string Pattern, string Method)> declaredRoutes)
    {
        if (endpoint.Methods is not { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Plugin custom endpoint '{endpoint.GetType().FullName}' must declare at least one HTTP method.");
        }

        foreach (var method in endpoint.Methods)
        {
            if (string.IsNullOrWhiteSpace(method))
            {
                throw new InvalidOperationException(
                    $"Plugin custom endpoint '{endpoint.GetType().FullName}' declares an empty HTTP method.");
            }

            var key = (normalizedPattern.ToUpperInvariant(), method.Trim().ToUpperInvariant());
            if (!declaredRoutes.Add(key))
            {
                throw new InvalidOperationException(
                    $"Duplicate plugin custom endpoint route '{key.Item2} {RoutePrefix}/{normalizedPattern}'.");
            }
        }
    }

    private static void MapOne(IEndpointRouteBuilder endpoints, MappedPluginEndpoint mapped)
    {
        var declaredMethods = mapped.Endpoint.Methods.ToArray();
        var exposesHeadFallback =
            declaredMethods.Any(HttpMethods.IsHead) &&
            !declaredMethods.Any(HttpMethods.IsGet);

        var pattern = $"{RoutePrefix}/{mapped.NormalizedPattern}";
        var builder = endpoints.MapMethods(pattern, declaredMethods, (HttpContext context, CancellationToken ct)
            => HandleAsync(mapped, context, ct))
            .CacheOutput(static policy => policy.NoCache())
            .WithTags("Plugins")
            .WithMetadata(FixedRouteTemplateMetadata.Plugin)
            .WithDisplayName($"Plugin endpoint: {pattern}");

        if (mapped.Endpoint.RequiresAuthorization)
        {
            builder.RequireAuthorization();
        }

        if (exposesHeadFallback)
        {
            var fallbackBuilder = endpoints.Map(
                    pattern,
                    context => InvokeFallbackAsync(mapped, context))
                .CacheOutput(static policy => policy.NoCache())
                .WithDisplayName($"Internal HEAD fallback for plugin endpoint: {pattern}")
                .ExcludeFromDescription()
                .WithMetadata(new ExplicitHeadOnlyEndpointMetadata(mapped.RouteMethods), FixedRouteTemplateMetadata.Plugin);

            if (mapped.Endpoint.RequiresAuthorization)
            {
                fallbackBuilder.RequireAuthorization();
            }
        }
    }

    private static async Task InvokeFallbackAsync(MappedPluginEndpoint mapped, HttpContext context)
    {
        var result = await HandleAsync(mapped, context, context.RequestAborted).ConfigureAwait(false);
        await result.ExecuteAsync(context).ConfigureAwait(false);
    }

    private static async Task<IResult> HandleAsync(
        MappedPluginEndpoint mapped,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (!IsPluginEndpointEnabled(context) ||
            !LicenseGate.IsEntitlementActive(context.RequestServices, FeatureCatalog.PluginSdkKey))
        {
            return Results.NotFound();
        }

        var pluginId = PluginIdOf(mapped.Endpoint);
        if (!mapped.RuntimeState.CircuitBreaker.IsAllowed(pluginId))
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var (request, payloadTooLarge) = await TryBuildRequestAsync(context, cancellationToken).ConfigureAwait(false);
        if (payloadTooLarge)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        return await InvokeIsolatedAsync(mapped, new EndpointInvocation(pluginId, request!, context), cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool IsPluginEndpointEnabled(HttpContext context)
    {
        var options = context.RequestServices.GetService<IOptionsMonitor<PluginOptions>>()?.CurrentValue
            ?? context.RequestServices.GetService<IOptions<PluginOptions>>()?.Value;
        return options is not { Enabled: false };
    }

    private static async Task<IResult> InvokeIsolatedAsync(
        MappedPluginEndpoint mapped,
        EndpointInvocation invocation,
        CancellationToken cancellationToken)
    {
        using var measure = PluginMetrics.Measure(invocation.PluginId, CustomEndpointExtensionPoint);
        using var timeoutCts = CreateEndpointTimeoutSource(mapped.RuntimeState.RequestTimeout, cancellationToken);
        try
        {
            var response = await mapped.Endpoint.HandleAsync(invocation.Request, timeoutCts.Token).ConfigureAwait(false);
            if (!IsValidPluginResponse(response))
            {
                measure.MarkFailed();
                return await FailEndpointAsync(mapped, invocation, StatusCodes.Status502BadGateway).ConfigureAwait(false);
            }

            if (mapped.RuntimeState.CircuitBreaker.RecordSuccess(invocation.PluginId))
            {
                await TryAuditRecoveryAsync(invocation).ConfigureAwait(false);
            }

            return new PluginEndpointResult(response);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            measure.MarkFailed();
            return await FailEndpointAsync(mapped, invocation, StatusCodes.Status504GatewayTimeout).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            measure.MarkFailed();
            return await FailEndpointAsync(mapped, invocation, StatusCodes.Status502BadGateway).ConfigureAwait(false);
        }
    }

    private static async Task<IResult> FailEndpointAsync(
        MappedPluginEndpoint mapped,
        EndpointInvocation invocation,
        int statusCode)
    {
        await RecordEndpointFailureAsync(mapped, invocation).ConfigureAwait(false);
        return Results.StatusCode(statusCode);
    }

    private static CancellationTokenSource CreateEndpointTimeoutSource(TimeSpan timeout, CancellationToken callerToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        if (timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            source.CancelAfter(timeout);
        }

        return source;
    }

    private static bool IsValidPluginResponse(PluginEndpointResponse? response)
        => response is not null && response.StatusCode is >= 100 and <= 599;

    private static async Task RecordEndpointFailureAsync(MappedPluginEndpoint mapped, EndpointInvocation invocation)
    {
        if (!mapped.RuntimeState.CircuitBreaker.RecordFailure(invocation.PluginId))
        {
            return;
        }

        var auditLog = invocation.Context.RequestServices.GetService<IAuditLog>();
        if (auditLog is not null)
        {
            await PluginExecutionAudit
                .RecordAutoDisabledAsync(auditLog, invocation.PluginId, CustomEndpointExtensionPoint, CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    private static async Task TryAuditRecoveryAsync(EndpointInvocation invocation)
    {
        var auditLog = invocation.Context.RequestServices.GetService<IAuditLog>();
        if (auditLog is not null)
        {
            await PluginExecutionAudit
                .RecordRecoveredAsync(auditLog, invocation.PluginId, CustomEndpointExtensionPoint, CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    private static string PluginIdOf(object instance)
    {
        var type = instance.GetType();
        return type.GetCustomAttribute<PluginAttribute>()?.Id ?? type.FullName ?? type.Name;
    }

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

        var headers = BuildFilteredHeaders(context.Request.Headers);

        var maxBodyBytes = ResolveMaxRequestBodyBytes(context);
        var (body, payloadTooLarge) = await ReadBodyAsync(context, maxBodyBytes, cancellationToken).ConfigureAwait(false);
        if (payloadTooLarge)
        {
            return (null, true);
        }

        var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId;
        return (new PluginEndpointRequest(
            context.Request.Method.ToUpperInvariant(),
            context.Request.Path.Value ?? string.Empty,
            routeValues.ToImmutable(),
            query.ToImmutable(),
            headers,
            body,
            context.User?.Identity?.Name)
        {
            TenantId = tenantId,
        }, false);
    }

    private static ImmutableDictionary<string, string?> BuildFilteredHeaders(IHeaderDictionary requestHeaders)
    {
        var headers = ImmutableDictionary.CreateBuilder<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in requestHeaders)
        {
            if (!SensitiveRequestHeaders.Contains(key))
            {
                headers[key] = value.ToString();
            }
        }

        return headers.ToImmutable();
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

    private static bool IsPermittedResponseHeader(string? key, string? value)
        => !string.IsNullOrWhiteSpace(key)
           && !BlockedResponseHeaders.Contains(key)
           && key.IndexOfAny(['\r', '\n', '\0']) < 0
           && (value is null || value.IndexOfAny(['\r', '\n', '\0']) < 0);

    private sealed record MappedPluginEndpoint
    {
        public required ICustomEndpoint Endpoint { get; init; }

        public required string NormalizedPattern { get; init; }

        public required IReadOnlyList<string> RouteMethods { get; init; }

        public required PluginEndpointRuntimeState RuntimeState { get; init; }
    }

    private readonly record struct EndpointInvocation(
        string PluginId,
        PluginEndpointRequest Request,
        HttpContext Context);

    private sealed class PluginEndpointResult(PluginEndpointResponse response) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);

            httpContext.Response.StatusCode = response.StatusCode;
            if (!string.IsNullOrEmpty(response.ContentType) && response.ContentType.IndexOfAny(['\r', '\n', '\0']) < 0)
            {
                httpContext.Response.ContentType = response.ContentType;
            }

            if (response.Headers is not null)
            {
                foreach (var (key, value) in response.Headers)
                {
                    if (IsPermittedResponseHeader(key, value))
                    {
                        httpContext.Response.Headers[key] = value;
                    }
                }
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
