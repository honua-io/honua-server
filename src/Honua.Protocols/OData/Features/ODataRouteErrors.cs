// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.RegularExpressions;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.OData.Services;
using Microsoft.AspNetCore.Http;

namespace Honua.Protocols.OData;

// Routing answers an unmatched OData path with an empty 404, so unmatched paths land here and get an OData error body.
internal static partial class ODataRouteErrors
{
    internal const string UnmatchedRoutePattern = "/odata/{**path}";

    private static readonly string[] JsonMediaTypes = ["application/json", ODataUtilityService.ParquetContentType];

    private static readonly string[] NonJsonSegments = ["$metadata", "$count", "$value", "$batch"];

    internal static IResult HandleUnmatchedRoute(HttpContext context)
    {
        var request = context.Request;
        var allowedMethods = UnmatchedProtocolRoutes.AllowedMethods(context, "/odata");
        if (allowedMethods.Count > 0)
        {
            context.Response.Headers.Allow = string.Join(", ", allowedMethods);
            return ODataUtilityService.CreateODataError(
                context,
                "MethodNotAllowed",
                $"{request.Method} is not supported on '{request.Path}'. Allowed: {string.Join(", ", allowedMethods)}.",
                StatusCodes.Status405MethodNotAllowed);
        }

        if (FindMalformedKeySegment(request.Path) is { } malformedSegment)
        {
            return ODataUtilityService.CreateODataError(
                context,
                "BadRequest",
                $"The key in '{malformedSegment}' is not valid.");
        }

        return ODataUtilityService.CreateODataError(
            context,
            "ResourceNotFound",
            $"No OData resource matches '{request.Path}'.",
            StatusCodes.Status404NotFound);
    }

    internal static async ValueTask<object?> RefuseNonJsonAcceptOnReadsAsync(
        EndpointFilterInvocationContext invocation,
        EndpointFilterDelegate next)
    {
        var request = invocation.HttpContext.Request;
        var accept = request.Headers.Accept;
        if (!HttpMethods.IsGet(request.Method)
            || ServesNonJsonRepresentation(request.Path)
            || request.Query.ContainsKey("$format")
            || request.Query.ContainsKey("format")
            || string.IsNullOrWhiteSpace(accept.ToString())
            || ContentNegotiationHelpers.TrySelectBestMediaType(JsonMediaTypes, accept, out _))
        {
            return await next(invocation).ConfigureAwait(false);
        }

        return ODataUtilityService.CreateODataError(
            invocation.HttpContext,
            "NotAcceptable",
            "This OData resource is available as application/json only.",
            StatusCodes.Status406NotAcceptable);
    }

    private static bool ServesNonJsonRepresentation(PathString path)
    {
        var value = path.Value ?? string.Empty;
        var lastSegment = value[(value.LastIndexOf('/') + 1)..];
        return NonJsonSegments.Contains(lastSegment, StringComparer.Ordinal);
    }

    private static string? FindMalformedKeySegment(PathString path)
        => (path.Value ?? string.Empty)
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .FirstOrDefault(segment => KeyedSegment().Match(segment) is { Success: true } keyed
                && !IsValidKey(keyed.Groups["set"].Value, keyed.Groups["key"].Value));

    private static bool IsValidKey(string entitySet, string key)
        => entitySet == "Layers" ? IsInt(key) : IsFeatureKey(key);

    private static bool IsFeatureKey(string key)
    {
        var parts = key.Split(',');
        return parts.Length switch
        {
            1 => IsInt(parts[0]),
            2 when parts[0].StartsWith("LayerId=", StringComparison.Ordinal)
                && parts[1].StartsWith("ObjectId=", StringComparison.Ordinal)
                => IsInt(parts[0]["LayerId=".Length..]) && IsLong(parts[1]["ObjectId=".Length..]),
            2 => IsInt(parts[0]) && IsLong(parts[1]),
            _ => false,
        };
    }

    private static bool IsInt(string value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    private static bool IsLong(string value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

    [GeneratedRegex(@"^(?<set>Layers|Features)\((?<key>.*)\)$")]
    private static partial Regex KeyedSegment();
}
