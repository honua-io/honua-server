// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.AspNetCore.Http;

namespace Honua.Infrastructure.Middleware;

// GeoServices and WMS errors travel as HTTP 200 with the error code in the body, so the transport status alone does
// not say how the request ended.
internal static class ServedOutcome
{
    private static readonly object ErrorKey = new();

    internal static int ResolveStatusCode(HttpContext context)
    {
        var transportStatus = context.Response.StatusCode;
        if (transportStatus >= StatusCodes.Status400BadRequest || Error(context) is not { } error)
        {
            return transportStatus;
        }

        return error.StatusCode;
    }

    internal static int? ErrorCode(HttpContext context)
        => Error(context)?.BodyCode;

    // The body code can differ from the status: 499 stands for 401, and a status without a body code of its own is sent as 500.
    internal static void RecordError(HttpContext context, int statusCode, int bodyCode)
        => context.Items[ErrorKey] = new ReportedError(statusCode, bodyCode);

    private static ReportedError? Error(HttpContext context)
        => context.Items.TryGetValue(ErrorKey, out var value) ? value as ReportedError : null;

    private sealed record ReportedError(int StatusCode, int BodyCode);
}
