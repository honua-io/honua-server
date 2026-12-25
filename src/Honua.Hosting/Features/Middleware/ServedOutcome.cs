// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.AspNetCore.Http;

namespace Honua.Infrastructure.Middleware;

// GeoServices and WMS errors travel as HTTP 200 with the error code in the body, so the transport status alone does
// not say how the request ended.
internal static class ServedOutcome
{
    private static readonly object ErrorCodeKey = new();
    private const int InvalidTokenCode = 498;
    private const int TokenRequiredCode = 499;

    internal static int ResolveStatusCode(HttpContext context)
    {
        var transportStatus = context.Response.StatusCode;
        if (transportStatus >= StatusCodes.Status400BadRequest || ErrorCode(context) is not { } errorCode)
        {
            return transportStatus;
        }

        return errorCode is InvalidTokenCode or TokenRequiredCode ? StatusCodes.Status401Unauthorized : errorCode;
    }

    internal static int? ErrorCode(HttpContext context)
        => context.Items.TryGetValue(ErrorCodeKey, out var value) && value is int errorCode ? errorCode : null;

    internal static void RecordErrorCode(HttpContext context, int errorCode)
        => context.Items[ErrorCodeKey] = errorCode;
}
