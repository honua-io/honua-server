// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Models;

namespace Honua.Infrastructure.Middleware;

// Routing answers an unmatched path with a bare 404, a wrong method with a bare 405 and a value it cannot
// bind with a bare 400. Everywhere except GeoServices REST, MCP and gRPC, whose clients read their own error
// formats, this writes the surface's error document instead (an OGC exception report for WMS, problem details
// elsewhere), keeping the status and the Allow header routing set.
internal sealed class ClientErrorEnvelopeMiddleware(RequestDelegate next)
{
    private const string OperationNotSupported = "OperationNotSupported";

    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));

    public async Task InvokeAsync(HttpContext context)
    {
        await _next(context).ConfigureAwait(false);

        if (!IsBareClientError(context) || !IsEnvelopedSurface(context.Request))
        {
            return;
        }

        var status = context.Response.StatusCode;
        var detail = Detail(context, status);
        if (ProtocolRequestClassifier.IsWmsAlias(context.Request.Path))
        {
            // The WMS alias formatter answers HTTP 200 as WMS 1.3.0 asks for service exceptions; routing's
            // unmatched path and wrong method keep their status.
            await WmsServiceExceptionReport.CreateXmlResult(context, OperationNotSupported, detail, status)
                .ExecuteAsync(context)
                .ConfigureAwait(false);
            return;
        }

        var errorResponse = new StandardErrorResponse(status, ProblemDetailsHelpers.GetTitle(status), detail);
        await StandardErrorResponseFormatter.WriteErrorAsync(context, errorResponse).ConfigureAwait(false);
    }

    // A handler that answers 404 itself chose that response; only routing's own bare 404 has no endpoint.
    internal static bool IsBareClientError(HttpContext context)
    {
        var response = context.Response;
        var status = response.StatusCode;
        return status is StatusCodes.Status400BadRequest or StatusCodes.Status404NotFound or StatusCodes.Status405MethodNotAllowed
            && (status != StatusCodes.Status404NotFound || context.GetEndpoint() is null)
            && !HttpMethods.IsHead(context.Request.Method)
            && !response.HasStarted
            && response.ContentLength is not > 0
            && string.IsNullOrEmpty(response.ContentType);
    }

    private static string Detail(HttpContext context, int status)
    {
        var path = context.Request.Path;
        var allowed = context.Response.Headers.Allow.ToString();
        return status switch
        {
            StatusCodes.Status400BadRequest => $"The request to '{path}' has a route or query value that is not valid.",
            StatusCodes.Status404NotFound => $"No resource or operation matches '{path}'.",
            _ when string.IsNullOrEmpty(allowed) => $"{context.Request.Method} is not supported on '{path}'.",
            _ => $"{context.Request.Method} is not supported on '{path}'. Allowed: {allowed}.",
        };
    }

    private static bool IsEnvelopedSurface(HttpRequest request)
        => !ProtocolRequestClassifier.IsGeoServices(request.Path)
            && !request.Path.StartsWithSegments("/rest/admin")
            && !request.Path.StartsWithSegments("/mcp")
            && (IsHttpApiSurface(request.Path) || !IsGrpcRequest(request));

    private static bool IsHttpApiSurface(PathString path)
        => ProtocolRequestClassifier.IsWfs(path)
            || path.StartsWithSegments("/api")
            || path.StartsWithSegments("/ogc")
            || path.StartsWithSegments("/rest")
            || path.StartsWithSegments("/stac");

    private static bool IsGrpcRequest(HttpRequest request)
        => request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true;
}

internal static class ClientErrorEnvelopeMiddlewareExtensions
{
    public static IApplicationBuilder UseClientErrorEnvelope(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<ClientErrorEnvelopeMiddleware>();
    }
}
