// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.Models;

// The client is told that the server failed, never why. The cause goes to the log under the correlation id the client has.
internal static partial class ServerErrorLog
{
    private const string Category = "Honua.Infrastructure.ServerErrors";

    internal static void Record(HttpContext context, Exception cause, int statusCode)
    {
        if (context.RequestServices?.GetService<ILoggerFactory>() is not { } loggers)
        {
            return;
        }

        var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
        RequestFailed(loggers.CreateLogger(Category), context.Request.Method, route, statusCode, context.TraceIdentifier, cause);
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "{RequestMethod} {RouteTemplate} answered {StatusCode}. Correlation {CorrelationId}")]
    private static partial void RequestFailed(
        ILogger logger, string requestMethod, string routeTemplate, int statusCode, string correlationId, Exception cause);
}
