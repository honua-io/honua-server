// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.MapServer.Models;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static class GeoServicesFeatureResource
{
    private static readonly string[] ForwardedQueryKeys = ["outFields", "returnGeometry", "outSR", "returnZ", "returnM"];

    internal static async Task<IResult> HandleAsync(
        GeoServicesFeatureResourceRequest request,
        string protocol,
        HttpContext context)
    {
        var cancellationToken = GeoServicesRequestValueHelpers.GetTimeoutAwareCancellationToken(context);
        var call = new FeatureResourceCall(request, protocol, context);
        var rejection = await ValidateRequestAsync(call, cancellationToken);
        if (rejection is not null)
        {
            return rejection;
        }

        using var scope = HonuaTelemetryScope.StartFeature(
            "feature",
            protocol,
            request.LayerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, request.ServiceId)
            .WithTag(HonuaTelemetry.Tags.Operation, "feature-resource");

        var (feature, errorResult) = await QueryFeatureAsync(call, cancellationToken);
        if (errorResult is not null)
        {
            return errorResult;
        }

        var featureElement = JsonSerializer.SerializeToElement(feature, FeatureServerJsonContext.Default.GeoServicesFeature);
        scope.SetSuccess(1);
        return Results.Json(
            new FeatureResourceResponse { Feature = featureElement },
            MapServerJsonContext.Default.FeatureResourceResponse,
            contentType: "application/json");
    }

    private static async Task<IResult?> ValidateRequestAsync(FeatureResourceCall call, CancellationToken cancellationToken)
    {
        var context = call.Context;
        var format = context.Request.Query.TryGetValue("f", out var formatValues) ? formatValues.ToString() : null;
        if (!IsJsonFormat(format))
        {
            return StandardErrorHelpers.CreateBadRequest(context, $"Output format '{format}' is not supported.");
        }

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var serviceResult = await ServiceResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator, call.Request.ServiceId, call.Protocol, context, cancellationToken: cancellationToken);
        return serviceResult.IsValid ? null : serviceResult.ErrorResult!;
    }

    private static async Task<(GeoServicesFeature? Feature, IResult? Error)> QueryFeatureAsync(
        FeatureResourceCall call, CancellationToken cancellationToken)
    {
        var (request, protocol, context) = call;
        if (!FeatureServerEndpoints.TryParseQueryParameters(
                BuildObjectIdQuery(request.FeatureId, context.Request.Query), out var queryParams, out var parseError))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters", [parseError ?? "Invalid feature request."]));
        }

        var queryHandler = context.RequestServices.GetRequiredService<FeatureServerQueryHandler>();
        var (queryResponse, errorResult) = await queryHandler.HandleServiceQueryLayerAsync(
            request.ServiceId,
            request.LayerId,
            queryParams,
            context,
            context.RequestServices.GetRequiredService<ICommonQueryValidator>(),
            protocol,
            cancellationToken);
        if (errorResult is not null)
        {
            return (null, errorResult);
        }

        return queryResponse?.Features is { Length: > 0 } features
            ? (features[0], null)
            : (null, StandardErrorHelpers.CreateNotFound(context,
                $"Feature '{request.FeatureId}' was not found in layer {request.LayerId}."));
    }

    private static Dictionary<string, StringValues> BuildObjectIdQuery(long featureId, IQueryCollection requestQuery)
    {
        var queryValues = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["objectIds"] = featureId.ToString(CultureInfo.InvariantCulture),
            ["where"] = "1=1",
            ["outFields"] = "*",
            ["returnGeometry"] = "true",
            ["f"] = "json"
        };

        foreach (var key in ForwardedQueryKeys)
        {
            if (requestQuery.TryGetValue(key, out var value) && !StringValues.IsNullOrEmpty(value))
            {
                queryValues[key] = value;
            }
        }

        return queryValues;
    }

    private static bool IsJsonFormat(string? format)
        => string.IsNullOrWhiteSpace(format) ||
           string.Equals(format, "json", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(format, "pjson", StringComparison.OrdinalIgnoreCase);
}

internal readonly record struct GeoServicesFeatureResourceRequest(string ServiceId, int LayerId, long FeatureId);

internal readonly record struct FeatureResourceCall(GeoServicesFeatureResourceRequest Request, string Protocol, HttpContext Context);
