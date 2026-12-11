// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.RegularExpressions;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.OData.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.Routing.Template;

namespace Honua.Protocols.OData;

// Routing answers an unmatched OData path with an empty 404, so unmatched paths land here and get an OData error body.
internal static partial class ODataRouteErrors
{
    internal const string UnmatchedRoutePattern = "/odata/{**path}";

    private static readonly string[] JsonMediaTypes = ["application/json", ODataUtilityService.ParquetContentType];

    internal static IResult HandleUnmatchedRoute(HttpContext context)
    {
        var request = context.Request;
        var allowedMethods = FindAllowedMethods(context);
        if (allowedMethods.Count > 0 && !allowedMethods.Contains(request.Method, StringComparer.OrdinalIgnoreCase))
        {
            context.Response.Headers.Allow = string.Join(", ", allowedMethods);
            return ODataUtilityService.CreateODataError(
                context,
                "MethodNotAllowed",
                $"{request.Method} is not supported on '{request.Path}'. Allowed: {string.Join(", ", allowedMethods)}.",
                StatusCodes.Status405MethodNotAllowed);
        }

        if (TryFindMalformedKey(request.Path, out var malformedSegment))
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

    internal static RouteHandlerBuilder RequireJsonAccept(this RouteHandlerBuilder builder)
        => builder.AddEndpointFilter(async (invocation, next) =>
        {
            var request = invocation.HttpContext.Request;
            var accept = request.Headers.Accept;
            if (request.Query.ContainsKey("$format")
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
        });

    private static List<string> FindAllowedMethods(HttpContext context)
    {
        var dataSource = context.RequestServices.GetRequiredService<EndpointDataSource>();
        var constraintResolver = context.RequestServices.GetRequiredService<IInlineConstraintResolver>();
        var allowed = new List<string>();
        foreach (var endpoint in dataSource.Endpoints.OfType<RouteEndpoint>())
        {
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
            if (methods is not { Count: > 0 }
                || endpoint.RoutePattern.RawText is not { } rawText
                || !rawText.StartsWith("/odata", StringComparison.OrdinalIgnoreCase)
                || !Matches(context, endpoint.RoutePattern, constraintResolver))
            {
                continue;
            }

            allowed.AddRange(methods.Where(method => !allowed.Contains(method, StringComparer.OrdinalIgnoreCase)));
        }

        return allowed;
    }

    private static bool Matches(HttpContext context, RoutePattern pattern, IInlineConstraintResolver constraintResolver)
    {
        var values = new RouteValueDictionary();
        if (!new TemplateMatcher(new RouteTemplate(pattern), new RouteValueDictionary()).TryMatch(context.Request.Path, values))
        {
            return false;
        }

        foreach (var (parameter, policies) in pattern.ParameterPolicies)
        {
            foreach (var policy in policies)
            {
                if (policy.Content is { } content
                    && constraintResolver.ResolveConstraint(content) is { } constraint
                    && !constraint.Match(context, null, parameter, values, RouteDirection.IncomingRequest))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool TryFindMalformedKey(PathString path, out string malformedSegment)
    {
        foreach (var segment in (path.Value ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            var keyed = KeyedSegment().Match(segment);
            if (!keyed.Success)
            {
                continue;
            }

            var key = keyed.Groups["key"].Value;
            var valid = keyed.Groups["set"].Value switch
            {
                "Layers" => IsInt(key),
                "Features" => IsFeatureKey(key),
                _ => true,
            };
            if (!valid)
            {
                malformedSegment = segment;
                return true;
            }
        }

        malformedSegment = string.Empty;
        return false;
    }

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
