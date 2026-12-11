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
        HttpContext context)
    {
        var format = context.Request.Query.TryGetValue("f", out var formatValues) ? formatValues.ToString() : null;
        if (!IsJsonFormat(format))
        {
            return StandardErrorHelpers.CreateBadRequest(context, $"Output format '{format}' is not supported.");
        }

        var cancellationToken = GeoServicesRequestValueHelpers.GetTimeoutAwareCancellationToken(context);
        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var serviceResult = await ServiceResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            request.ServiceId,
            request.Protocol,
            context,
            cancellationToken: cancellationToken);
        if (!serviceResult.IsValid)
        {
            return serviceResult.ErrorResult!;
        }

        using var scope = HonuaTelemetryScope.StartFeature(
            "feature",
            request.Protocol,
            request.LayerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, request.ServiceId)
            .WithTag(HonuaTelemetry.Tags.Operation, "feature-resource");

        if (!FeatureServerEndpoints.TryParseQueryParameters(
                BuildObjectIdQuery(request.FeatureId, context.Request.Query),
                out var queryParams,
                out var parseError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [parseError ?? "Invalid feature request."]);
        }

        var queryHandler = context.RequestServices.GetRequiredService<FeatureServerQueryHandler>();
        var (queryResponse, errorResult) = await queryHandler.HandleServiceQueryLayerAsync(
            request.ServiceId,
            request.LayerId,
            queryParams,
            context,
            context.RequestServices.GetRequiredService<ICommonQueryValidator>(),
            request.Protocol,
            cancellationToken);
        if (errorResult is not null)
        {
            return errorResult;
        }

        var feature = queryResponse?.Features is { Length: > 0 } features ? features[0] : null;
        if (feature is null)
        {
            return StandardErrorHelpers.CreateNotFound(context,
                $"Feature '{request.FeatureId}' was not found in layer {request.LayerId}.");
        }

        var featureElement = JsonSerializer.SerializeToElement(feature, FeatureServerJsonContext.Default.GeoServicesFeature);
        var response = new FeatureResourceResponse { Feature = featureElement };

        scope.SetSuccess(1);
        return Results.Json(response, MapServerJsonContext.Default.FeatureResourceResponse, contentType: "application/json");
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

internal readonly record struct GeoServicesFeatureResourceRequest(
    string ServiceId,
    int LayerId,
    long FeatureId,
    string Protocol);
