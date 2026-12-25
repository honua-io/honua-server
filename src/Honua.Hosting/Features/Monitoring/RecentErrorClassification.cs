// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Net;
using Honua.Infrastructure.Models;

namespace Honua.Infrastructure.Monitoring;

// Every value returned here is defined in code, so it can leave the server where a message or a path cannot.
internal static class RecentErrorClassification
{
    internal const string UnknownErrorType = "HttpError";
    internal const string UnmatchedRoute = "unmatched";

    private static readonly FrozenSet<string> OgcExceptionCodes = new[]
    {
        "AccessDenied",
        "InvalidCRS",
        "InvalidDimensionValue",
        "InvalidFormat",
        "InvalidParameterValue",
        "InvalidPoint",
        "InvalidUpdateSequence",
        "LayerNotDefined",
        "LayerNotQueryable",
        "MissingParameterValue",
        "NoApplicableCode",
        "OperationNotSupported",
        "PointIJOutOfRange",
        "StyleNotDefined",
        "TileOutOfRange",
        "VersionNegotiationFailed",
    }.ToFrozenSet(StringComparer.Ordinal);

    internal static string ErrorTypeOf(StandardErrorResponse errorResponse)
        => errorResponse.ExceptionType is { } exceptionType && ShippedAssemblies.Contains(exceptionType)
            ? exceptionType.Name
            : StatusName(errorResponse.StatusCode);

    internal static string ErrorTypeOf(string exceptionCode, int statusCode)
        => OgcExceptionCodes.Contains(exceptionCode) ? exceptionCode : StatusName(statusCode);

    internal static string RouteTemplateOf(HttpContext context)
        => context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { Length: > 0 } template } endpoint
            ? endpoint.Metadata.GetMetadata<FixedRouteTemplateMetadata>()?.Template ?? template
            : UnmatchedRoute;

    private static string StatusName(int statusCode)
        => Enum.IsDefined((HttpStatusCode)statusCode) ? ((HttpStatusCode)statusCode).ToString() : UnknownErrorType;
}
