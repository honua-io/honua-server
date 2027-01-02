// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Metadata.Caching;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using InfrastructureLog = Honua.Infrastructure.Logging.ProtocolRequestLog;

namespace Honua.Infrastructure.Middleware;

internal sealed class LimitsEnforcementMiddleware(
    RequestDelegate next,
    ILogger<LimitsEnforcementMiddleware> logger,
    IOptions<LimitsOptions> limitsOptions)
{
    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));
    private readonly ILogger<LimitsEnforcementMiddleware> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly LimitsOptions _limits = limitsOptions?.Value ?? throw new ArgumentNullException(nameof(limitsOptions));

    public async Task InvokeAsync(HttpContext context)
    {
        // 1. Apply request body size limits early across every HTTP method (covers chunked uploads and GET/DELETE bodies)
        var maxPayloadSize = ResolveMaxPayloadSize(context, _limits);
        ApplyRequestBodyLimit(context, maxPayloadSize);

        // 2. Validate request payload size early when Content-Length is present
        if (!ValidatePayloadSize(context, maxPayloadSize))
        {
            await OversizedPayloadRejection.WriteAsync(context, maxPayloadSize);
            return;
        }

        // 3. Set up request timeout cancellation token and link it into RequestAborted for non-streamed routes
        using var requestTimeout = new TransferAwareRequestTimeout(ResolveRequestTimeout(context.GetEndpoint()));
        context.Response.OnStarting(TransferAwareRequestTimeout.StopOnceOnlyTransferRemains, (context.Response, requestTimeout));
        var timeoutCts = requestTimeout.Source;
        var originalRequestAborted = context.RequestAborted;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(originalRequestAborted, timeoutCts.Token);

        // Make the timeout token available to downstream handlers and body readers
        context.Items["LimitsTimeoutToken"] = linkedCts.Token;
        if (!IsStreamedUpload(context, context.GetEndpoint()))
        {
            context.RequestAborted = linkedCts.Token;
        }

        // 4. Log request processing start with limits context
        var requestPath = context.Request.Path.Value ?? string.Empty;
        InfrastructureLog.RequestProcessingStarted(_logger, context.Request.Method, requestPath,
            context.Request.ContentLength ?? 0, _limits.Connections.RequestTimeout.TotalSeconds);

        try
        {
            // Continue to next middleware
            await _next(context);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !originalRequestAborted.IsCancellationRequested)
        {
            // Restore the original token before writing 408 so response serialization is not canceled.
            context.RequestAborted = originalRequestAborted;
            await HandleRequestTimeoutAsync(context, requestPath);
        }
        catch (OperationCanceledException) when (originalRequestAborted.IsCancellationRequested)
        {
            // Client disconnected before the response started; record 499 for outer telemetry.
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = RequestTelemetryClassifier.ClientClosedRequestStatusCode;
            }
        }
        catch (Exception ex)
        {
            InfrastructureLog.RequestProcessingError(_logger, requestPath, ex.GetType().Name, ex.Message, ex);
            throw;
        }
        finally
        {
            context.RequestAborted = originalRequestAborted;
        }
    }

    // A live stream runs until the client leaves, and a download runs as long as the client's connection needs.
    private TimeSpan ResolveRequestTimeout(Endpoint? endpoint)
        => HeadRequestSupport.IsLongLivedStreamEndpoint(endpoint)
           || endpoint?.Metadata.GetMetadata<StreamedDownloadEndpointMetadata>() is not null
            ? Timeout.InfiniteTimeSpan
            : _limits.Connections.RequestTimeout;

    private async Task HandleRequestTimeoutAsync(HttpContext context, string requestPath)
    {
        InfrastructureLog.RequestTimedOut(_logger, requestPath, _limits.Connections.RequestTimeout.TotalSeconds);

        if (context.Response.HasStarted)
        {
            // Abort so chunked/HTTP2 framing terminates abnormally rather than looking like a complete response.
            context.Abort();
            return;
        }

        await WriteErrorResponseAsync(context, 408, "Request timeout",
            $"Request exceeded maximum allowed time of {_limits.Connections.RequestTimeout.TotalSeconds} seconds");
    }

    internal static bool HasRequestBody(HttpContext context)
    {
        string method = context.Request.Method;
        return string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(method, "PUT", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(method, "PATCH", StringComparison.OrdinalIgnoreCase);
    }

    private bool ValidatePayloadSize(HttpContext context, long maxPayloadSize)
    {
        long? contentLength = context.Request.ContentLength;

        // If content length is not provided, we'll let it proceed and rely on
        // the request body size limits configured at the Kestrel level
        if (!contentLength.HasValue)
        {
            var requestPath = context.Request.Path.Value ?? string.Empty;
            InfrastructureLog.PayloadSizeValidationSkipped(_logger, requestPath);
            return true;
        }

        if (contentLength.Value > maxPayloadSize)
        {
            var requestPath = context.Request.Path.Value ?? string.Empty;
            InfrastructureLog.PayloadSizeExceeded(_logger, requestPath, contentLength.Value, maxPayloadSize);
            return false;
        }

        return true;
    }

    internal static long ResolveMaxPayloadSize(HttpContext context, LimitsOptions limits)
    {
        if (!HasRequestBody(context))
        {
            return ResolveReadOnlyCeiling(limits);
        }

        // Implicit routing has already run, so a missing endpoint is a path that
        // only looks like an import (for example /x/admin/import/upload). Those
        // requests stay on the edit ceiling instead of the 500 MB import grant.
        var endpoint = context.GetEndpoint();
        if (endpoint is null)
        {
            return limits.Edits.MaxPayloadSize;
        }

        if (endpoint.Metadata.GetMetadata<ReadOnlyRequestMetadata>() is not null
            || IsAnonymousNonEditEndpoint(context, endpoint))
        {
            return ResolveReadOnlyCeiling(limits);
        }

        var classified = endpoint.Metadata.GetMetadata<StreamedUploadEndpointMetadata>()?.MaxRequestBytes
            ?? ImportPayloadSize.Resolve(context.Request.Path.Value, limits);
        if (classified <= limits.Edits.MaxPayloadSize)
        {
            return classified;
        }

        // The larger ceiling belongs to the matched upload route, so a raw-body upload gets the same
        // ceiling as a multipart one. Urlencoded bodies are buffered whole by form parsing and no
        // upload route accepts one, so they keep the edit ceiling. Anonymous callers are clamped
        // after authentication.
        return IsStreamedUpload(context, endpoint)
            ? classified
            : limits.Edits.MaxPayloadSize;
    }

    private static bool IsStreamedUpload(HttpContext context, Endpoint? endpoint)
        => endpoint?.Metadata.GetMetadata<StreamedUploadEndpointMetadata>() is not null
           && !IsUrlEncodedForm(context.Request.ContentType);

    internal static long ResolveReadOnlyCeiling(LimitsOptions limits)
        => Math.Min(limits.Query.MaxReadOnlyPayloadSize, limits.Edits.MaxPayloadSize);

    internal static bool IsAnonymousNonEditEndpoint(HttpContext context, Endpoint endpoint)
        => IsAnonymousAccessibleEndpoint(endpoint)
           && context.User?.Identity?.IsAuthenticated != true
           && !IsEditOrUploadEndpoint(context.Request.Path.Value, endpoint);

    internal static bool IsAnonymousAccessibleEndpoint(Endpoint endpoint)
        => endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null
           || endpoint.Metadata.GetMetadata<IAuthorizeData>() is null;

    internal static bool IsEditOrUploadEndpoint(string? path, Endpoint endpoint)
        => endpoint.Metadata.GetMetadata<StreamedUploadEndpointMetadata>() is not null
           || endpoint.Metadata.GetMetadata<HandlerAuthorizedEndpointMetadata>() is not null
           || IsEditOrUploadPath(path);

    internal static bool IsEditOrUploadPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        return path.Contains("/applyEdits", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/addFeatures", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/updateFeatures", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/deleteFeatures", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/addAttachment", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/updateAttachment", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/deleteAttachments", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/admin/import/", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/admin/scenes/ingest/", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/admin/geocoding/reference-data/import", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/execution", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/submitJob", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/transactions", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/Utilities/Geometry/GeometryServer/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUrlEncodedForm(string? contentType)
        => !string.IsNullOrEmpty(contentType)
           && MediaTypeHeaderValue.TryParse(contentType, out var mediaType)
           && mediaType.MediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);

    private static void ApplyRequestBodyLimit(HttpContext context, long maxPayloadSize)
    {
        var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature == null || feature.IsReadOnly)
        {
            return;
        }

        feature.MaxRequestBodySize = maxPayloadSize;
    }

    private static Task WriteErrorResponseAsync(HttpContext context, int statusCode, string error, string details)
    {
        var errorResponse = new StandardErrorResponse(statusCode, error, details);
        var result = StandardErrorResponseFormatter.FormatError(context, errorResponse);
        return result.ExecuteAsync(context);
    }
}

internal sealed class TransferAwareRequestTimeout(TimeSpan timeout) : IDisposable
{
    private bool _disposed;

    public CancellationTokenSource Source { get; } = new(timeout);

    // A response whose length is known when it starts is already produced, so the time left is the client's
    // transfer, which the request timeout does not bound.
    public static Task StopOnceOnlyTransferRemains(object state)
    {
        var (response, requestTimeout) = ((HttpResponse, TransferAwareRequestTimeout))state;
        if (response.ContentLength is > 0 && !requestTimeout._disposed)
        {
            requestTimeout.Source.CancelAfter(Timeout.InfiniteTimeSpan);
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _disposed = true;
        Source.Dispose();
    }
}

public static class LimitsEnforcementMiddlewareExtensions
{
    public static IApplicationBuilder UseLimitsEnforcement(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<LimitsEnforcementMiddleware>();
    }

    // After portal-token authentication, an anonymous caller is taken off an import-scale body ceiling.
    public static IApplicationBuilder UseAnonymousImportPayloadClamp(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<AnonymousImportPayloadClampMiddleware>();
    }
}

internal sealed class AnonymousImportPayloadClampMiddleware(
    RequestDelegate next,
    IOptions<LimitsOptions> limitsOptions)
{
    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));
    private readonly LimitsOptions _limits = limitsOptions?.Value ?? throw new ArgumentNullException(nameof(limitsOptions));

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.User?.Identity?.IsAuthenticated == true || HandlerValidatesUploadCredential(context.GetEndpoint()))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var resolution = ResolveClampedCeiling(context);
        if (resolution is null)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var (ceiling, rejectImmediately) = resolution.Value;
        var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false })
        {
            feature.MaxRequestBodySize = ceiling;
        }

        if (rejectImmediately && context.Request.ContentLength is long contentLength && contentLength > ceiling)
        {
            await OversizedPayloadRejection.WriteAsync(context, ceiling).ConfigureAwait(false);
            return;
        }

        await _next(context).ConfigureAwait(false);
    }

    // The upload's own credential is checked by its handler before it reads the body, so the caller has no identity yet.
    private static bool HandlerValidatesUploadCredential(Endpoint? endpoint)
        => endpoint?.Metadata.GetMetadata<EndpointValidatesApiKeyHeader>() is not null
           && endpoint.Metadata.GetMetadata<StreamedUploadEndpointMetadata>() is not null;

    private (long Ceiling, bool RejectImmediately)? ResolveClampedCeiling(HttpContext context)
    {
        var classified = ImportPayloadSize.Resolve(context.Request.Path.Value, _limits);
        if (IsImportScale(classified))
        {
            return (_limits.Edits.MaxPayloadSize, true);
        }

        if (ShouldClampAnonymousBody(context))
        {
            return (LimitsEnforcementMiddleware.ResolveReadOnlyCeiling(_limits), true);
        }

        if (IsAuthorizationProtectedEndpoint(context))
        {
            // Keep body reading clamped without preempting the 401 challenge from UseAuthorization().
            return (LimitsEnforcementMiddleware.ResolveReadOnlyCeiling(_limits), false);
        }

        return null;
    }

    private static bool ShouldClampAnonymousBody(HttpContext context)
        => context.GetEndpoint() is { } endpoint
           && (!LimitsEnforcementMiddleware.HasRequestBody(context)
               || endpoint.Metadata.GetMetadata<ReadOnlyRequestMetadata>() is not null
               || (LimitsEnforcementMiddleware.IsAnonymousAccessibleEndpoint(endpoint)
                   && (endpoint.Metadata.GetMetadata<HandlerAuthorizedEndpointMetadata>() is not null
                       || !LimitsEnforcementMiddleware.IsEditOrUploadPath(context.Request.Path.Value))));

    private static bool IsAuthorizationProtectedEndpoint(HttpContext context)
        => context.GetEndpoint() is { } endpoint
           && endpoint.Metadata.GetMetadata<IAuthorizeData>() is not null
           && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null;

    private bool IsImportScale(long classified)
        => classified > _limits.Edits.MaxPayloadSize
           && (classified == _limits.Imports.MaxImportSize
               || classified == _limits.Imports.MaxTilePackageSize
               || classified == _limits.Imports.MaxSyncImportSize);
}
