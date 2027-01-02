// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Monitoring;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.Models;

// The client is told that the server failed, never why. The cause goes to the log under the correlation id the client has.
internal static partial class ServerErrorLog
{
    private const string Category = "Honua.Infrastructure.ServerErrors";
    private const string TelemetryRecordedItemKey = "Honua.EnhancedExceptionTelemetry.Recorded";

    internal static void Record(HttpContext context, Exception cause, int statusCode)
    {
        RecordExceptionTelemetry(context, cause, statusCode);

        if (context.RequestServices?.GetService<ILoggerFactory>() is not { } loggers)
        {
            return;
        }

        var route = ResolveRouteTemplate(context);
        RequestFailed(loggers.CreateLogger(Category), context.Request.Method, route, statusCode, context.TraceIdentifier, cause);
    }

    internal static void RecordExceptionTelemetry(HttpContext context, Exception cause, int statusCode)
    {
        UnreachableDatabase.MarkWhenCausedBy(context, cause);
        if (statusCode < StatusCodes.Status500InternalServerError ||
            (cause is OperationCanceledException && context.RequestAborted.IsCancellationRequested) ||
            context.Items.ContainsKey(TelemetryRecordedItemKey))
        {
            return;
        }

        if (context.RequestServices?.GetService<EnhancedExceptionTelemetry>() is not { } telemetry)
        {
            return;
        }

        context.Items[TelemetryRecordedItemKey] = true;
        var route = ResolveRouteTemplate(context);
        telemetry.RecordException(cause, new ExceptionContext
        {
            CorrelationId = context.TraceIdentifier,
            OperationType = route,
            EmitLog = false,
            AdditionalProperties = new Dictionary<string, object>
            {
                ["RequestPath"] = route,
                ["HttpMethod"] = context.Request.Method,
                ["StatusCode"] = statusCode
            }
        });
    }

    private static string ResolveRouteTemplate(HttpContext context)
        => (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "{RequestMethod} {RouteTemplate} answered {StatusCode}. Correlation {CorrelationId}")]
    private static partial void RequestFailed(
        ILogger logger, string requestMethod, string routeTemplate, int statusCode, string correlationId, Exception cause);
}
