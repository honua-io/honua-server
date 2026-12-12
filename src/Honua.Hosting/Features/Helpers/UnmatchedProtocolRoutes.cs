// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.Routing.Template;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Helpers;

// Routing answers a path no endpoint matches with an empty 404. A protocol maps this fallback under
// its prefix so every miss gets that protocol's error body: 405 with Allow for a known path and the
// wrong method, 400 for a known path with a malformed parameter, 404 otherwise.
internal static class UnmatchedProtocolRoutes
{
    public static IEndpointConventionBuilder MapUnmatchedRouteErrors(this IEndpointRouteBuilder endpoints, string prefix)
        => endpoints.MapFallback(prefix + "/{**path}", context => HandleAsync(context, prefix));

    internal static Task HandleAsync(HttpContext context, string prefix)
        => Resolve(context, prefix).ExecuteAsync(context);

    internal static IResult Resolve(HttpContext context, string prefix)
    {
        var request = context.Request;
        var match = MatchRoutes(context, prefix);
        if (match.AllowedMethods.Count > 0)
        {
            context.Response.Headers.Allow = string.Join(", ", match.AllowedMethods);
            return StandardErrorHelpers.CreateMethodNotAllowed(
                context,
                $"{request.Method} is not supported on '{request.Path}'. Allowed: {string.Join(", ", match.AllowedMethods)}.");
        }

        return match.MalformedParameter is { } parameter
            ? StandardErrorHelpers.CreateBadRequest(context, $"The '{parameter}' segment of '{request.Path}' is not valid.")
            : StandardErrorHelpers.CreateNotFound(context, $"No resource matches '{request.Path}'.");
    }

    // Methods of the endpoints whose template and constraints accept the path. Empty when the
    // request's own method is among them, because then the miss is not a method mismatch.
    public static List<string> AllowedMethods(HttpContext context, string prefix)
        => MatchRoutes(context, prefix).AllowedMethods;

    private static RouteMatch MatchRoutes(HttpContext context, string prefix)
    {
        var dataSource = context.RequestServices.GetRequiredService<EndpointDataSource>();
        var constraintResolver = context.RequestServices.GetRequiredService<IInlineConstraintResolver>();
        var allowed = new List<string>();
        string? malformedParameter = null;
        foreach (var endpoint in dataSource.Endpoints.OfType<RouteEndpoint>())
        {
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
            if (methods is not { Count: > 0 }
                || endpoint.RoutePattern.RawText is not { } rawText
                || !rawText.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var values = new RouteValueDictionary();
            if (!new TemplateMatcher(new RouteTemplate(endpoint.RoutePattern), new RouteValueDictionary())
                    .TryMatch(context.Request.Path, values))
            {
                continue;
            }

            if (FirstFailedConstraint(context, endpoint.RoutePattern, values, constraintResolver) is { } failed)
            {
                malformedParameter ??= failed;
                continue;
            }

            allowed.AddRange(methods.Where(method => !allowed.Contains(method, StringComparer.OrdinalIgnoreCase)));
        }

        return allowed.Contains(context.Request.Method, StringComparer.OrdinalIgnoreCase)
            ? new RouteMatch([], malformedParameter)
            : new RouteMatch(allowed, malformedParameter);
    }

    private static string? FirstFailedConstraint(
        HttpContext context,
        RoutePattern pattern,
        RouteValueDictionary values,
        IInlineConstraintResolver constraintResolver)
    {
        foreach (var (parameter, policies) in pattern.ParameterPolicies)
        {
            foreach (var policy in policies)
            {
                if (policy.Content is { } content
                    && constraintResolver.ResolveConstraint(content) is { } constraint
                    && !constraint.Match(context, null, parameter, values, RouteDirection.IncomingRequest))
                {
                    return parameter;
                }
            }
        }

        return null;
    }

    private readonly record struct RouteMatch(List<string> AllowedMethods, string? MalformedParameter);
}
