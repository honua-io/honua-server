// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Logging;

namespace Honua.Infrastructure.Middleware;

// The request log writes its line when a request ends, so a request that hangs, or that is cut off by a crash,
// is named only here.
internal sealed partial class UnfinishedRequestWarningMiddleware(
    RequestDelegate next, TimeProvider time, ILogger<UnfinishedRequestWarningMiddleware> logger)
{
    internal static readonly TimeSpan Threshold = TimeSpan.FromMinutes(1);

    public async Task InvokeAsync(HttpContext context)
    {
        // Disposal waits for a running callback, so the callback never sees the context of a later request.
        await using var timer = time.CreateTimer(WarnUnfinished, context, Threshold, Timeout.InfiniteTimeSpan).ConfigureAwait(false);
        await next(context).ConfigureAwait(false);
    }

    private void WarnUnfinished(object? state)
    {
        var context = (HttpContext)state!;
        if (RequestTelemetryClassifier.IsLongLivedConnection(context) || !logger.IsEnabled(LogLevel.Warning))
        {
            return;
        }

        LogUnfinished(logger, context.Request.Method, LogValueRedactor.SanitizeForLog(context.Request.Path.Value),
            context.TraceIdentifier, Threshold.TotalSeconds);
    }

    [LoggerMessage(
        EventId = 9713,
        Level = LogLevel.Warning,
        Message = "HTTP {RequestMethod} {RequestPath} is still running after {ElapsedSeconds} s (request id {RequestCorrelationId})")]
    private static partial void LogUnfinished(
        ILogger logger, string requestMethod, string requestPath, string requestCorrelationId, double elapsedSeconds);
}
