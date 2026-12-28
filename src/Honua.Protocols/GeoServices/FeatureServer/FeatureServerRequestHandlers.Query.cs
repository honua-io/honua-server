// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    // Matches QueryLimits.MaxRecordCount. Larger lists are a 400 here so they never
    // become one SQL parameter per id (Postgres 65535, SQL Server 2100).
    private const int MaxQueryObjectIds = 10_000;

    private static long[] DeduplicateObjectIds(long[] objectIds)
    {
        var seen = new HashSet<long>(objectIds.Length);
        var unique = new List<long>(objectIds.Length);
        foreach (var objectId in objectIds)
        {
            if (seen.Add(objectId))
            {
                unique.Add(objectId);
            }
        }

        return unique.Count == objectIds.Length ? objectIds : unique.ToArray();
    }

    private static async Task<IResult> HandleQueryFeaturesGet(
        string serviceId,
        int layerId,
        HttpContext context,
        [FromServices] FeatureServerQueryHandler queryHandler,
        [FromServices] ICommonQueryValidator queryValidator)
    {
        if (!TryValidateAllowedParameters(context.Request.Query, queryValidator, AllowedQueryParameters.Query, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        if (!TryParseQueryParameters(ToCaseInsensitiveDictionary(context.Request.Query), out var queryParams, out var parseError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [parseError ?? "Invalid query parameter."]);
        }

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        return await queryHandler.HandleQueryFeaturesAsync(
            serviceId,
            layerId,
            queryParams,
            context,
            queryValidator,
            cancellationToken);
    }

    private static async Task<IResult> HandleQueryFeaturesPost(
        string serviceId,
        int layerId,
        HttpContext context,
        [FromServices] FeatureServerQueryHandler queryHandler,
        [FromServices] ICommonQueryValidator queryValidator)
    {
        if (!TryValidateAllowedParameters(context.Request.Query, queryValidator, AllowedQueryParameters.Query, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var (values, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (values == null)
        {
            if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
            }

            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [readError ?? "Invalid request body."]);
        }

        if (!TryValidateAllowedParameters(values, queryValidator, AllowedQueryParameters.Query, out error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        var mergedValues = ToCaseInsensitiveDictionary(context.Request.Query);
        foreach (var pair in values)
        {
            mergedValues[pair.Key] = pair.Value;
        }

        if (!TryParseQueryParameters(mergedValues, out var queryParams, out var parseError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [parseError ?? "Invalid query parameter."]);
        }

        return await queryHandler.HandleQueryFeaturesAsync(
            serviceId,
            layerId,
            queryParams,
            context,
            queryValidator,
            cancellationToken);
    }

    private static Task<IResult> HandleServiceQueryFeaturesGet(
        string serviceId,
        HttpContext context,
        [FromServices] FeatureServerQueryHandler queryHandler,
        [FromServices] ICommonQueryValidator queryValidator)
        => HandleServiceQueryFeaturesAsync(serviceId, context, queryHandler, queryValidator);

    // GSR Map/Feature services accept BOTH GET and POST for the service-level query
    // operation; clients POST large layerDefs/layers arrays that exceed URL limits.
    // The POST companion merges the form body over the query string
    // and shares this handler; it is AllowAnonymous because the per-layer access policy is
    // enforced below via RequireAnyResourceAccess/FilterAccessibleLayersV2.
    private static Task<IResult> HandleServiceQueryFeaturesPost(
        string serviceId,
        HttpContext context,
        [FromServices] FeatureServerQueryHandler queryHandler,
        [FromServices] ICommonQueryValidator queryValidator)
        => HandleServiceQueryFeaturesAsync(serviceId, context, queryHandler, queryValidator);

    private static async Task<IResult> HandleServiceQueryFeaturesAsync(
        string serviceId,
        HttpContext context,
        FeatureServerQueryHandler queryHandler,
        ICommonQueryValidator queryValidator)
    {
        var cancellationToken = GetTimeoutAwareCancellationToken(context);

        var values = ToCaseInsensitiveDictionary(context.Request.Query);
        if (HttpMethods.IsPost(context.Request.Method))
        {
            var (bodyValues, bodyReadError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
            if (bodyValues == null)
            {
                if (TryGetUnsupportedMediaType(bodyReadError, out var receivedContentType))
                {
                    return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
                }

                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid query parameters",
                    [bodyReadError ?? "Invalid request body."]);
            }

            foreach (var pair in bodyValues)
            {
                values[pair.Key] = pair.Value;
            }
        }

        if (!TryValidateAllowedParameters(
                values,
                queryValidator,
                FeatureServerServiceQueryAllowedParameters,
                out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        var requestedFormat = GetValueString(values, "f");

        using var scope = HonuaTelemetryScope.StartFeature(
            "query",
            HonuaTelemetry.Protocols.FeatureServer,
            "service",
            context.TraceIdentifier);
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var serviceValidationResult = await FeatureServerResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            context,
            logger: null,
            cancellationToken);
        if (!serviceValidationResult.IsValid)
        {
            return serviceValidationResult.ErrorResult!;
        }

        // Validate output format only after the service is confirmed to exist, so a
        // missing service returns 404 rather than a misleading 400 (e.g. f=html).
        // BH2-011: The service query endpoint always returns a ServiceQueryResponse (JSON),
        // not per-layer binary formats. Validate against JsonOnlyFormats so that f=geojson,
        // f=pbf, f=fgb, etc. are rejected here rather than passing the outer check and then
        // being rejected by the inner per-layer handler with a confusing HTTP 400 inside a
        // 200-looking partial loop. The per-layer handler already validates against
        // JsonOnlyFormats so this brings the outer guard into alignment with it.
        if (!TryValidateOutputFormat(requestedFormat, FeatureServerEndpoints.JsonOnlyFormats, out _, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [formatError ?? "Output format is not supported."]);
        }

        var queryValues = new Dictionary<string, StringValues>(values, StringComparer.OrdinalIgnoreCase);
        queryValues.Remove("layerId");
        queryValues.Remove("layers");
        queryValues.Remove("layerDefs");

        if (!TryParseQueryParameters(queryValues, out var queryParams, out var parseError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [parseError ?? "Invalid query parameter."]);
        }

        var service = serviceValidationResult.Service!;
        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!TryResolveRequestedServiceLayersV2(new(service, snapshot, context, values), out var selectedLayers, out _, out var selectionError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [selectionError ?? "Invalid layer selection."]);
        }

        var access = await AccessPolicyHelpers.EvaluateResourceAccessSetAsync(
            context,
            selectedLayers.Select(pair => pair.Resource),
            service,
            AuthorizationOperation.Query,
            cancellationToken).ConfigureAwait(false);
        var accessError = access.RequireAny(selectedLayers.Select(pair => pair.Resource));
        if (accessError != null)
        {
            return accessError;
        }

        var layerDefsResult = LayerDefsParser.ParseDefinitions(GetValueString(values, "layerDefs"), queryValidator);
        if (layerDefsResult.Error is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [layerDefsResult.Error]);
        }

        if (ValidateServiceSpatialAndTemporalSyntax(context, queryParams) is { } syntaxError)
        {
            return syntaxError;
        }

        var accessibleLayers = FilterAccessibleLayersV2(access, snapshot, selectedLayers);
        var layerResults = new List<ServiceQueryLayerResponse>(accessibleLayers.Length);

        foreach (var (publication, resource) in accessibleLayers)
        {
            var publicLayerId = ResolveServiceQueryLayerId(snapshot, publication, resource);
            if (publicLayerId < 0)
            {
                return StandardErrorHelpers.CreateNotFound(context,
                    $"Layer '{resource.Metadata.Name}' is not bound to a service layer.");
            }

            var (layerQueryParams, layerParamError) = BuildServiceLayerQueryParameters(
                context,
                new ServiceLayerQueryAdjustment(queryParams, queryValues, resource),
                layerDefsResult.Definitions.TryGetValue(publicLayerId, out var layerDef) ? layerDef : null);
            if (layerParamError is not null)
            {
                return layerParamError;
            }

            var (queryResponse, errorResult) = await queryHandler.HandleServiceQueryLayerAsync(
                serviceId,
                publicLayerId,
                layerQueryParams!,
                context,
                queryValidator,
                requiredProtocol: null,
                cancellationToken);
            if (errorResult != null)
            {
                return errorResult;
            }

            layerResults.Add(MapServiceQueryLayerResponse(publicLayerId, queryResponse!));
        }

        var response = new ServiceQueryResponse
        {
            Layers = [.. layerResults]
        };

        scope.SetSuccess(layerResults.Count);
        return Results.Json(
            response,
            FeatureServerJsonContext.Default.ServiceQueryResponse,
            contentType: "application/json");
    }

    private static int ResolveServiceQueryLayerId(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        MetadataV2Object resource)
        => publication.LayerIndex
           ?? snapshot.ResolveStorageLayerId(publication)
           ?? snapshot.ResolveStorageLayerId(resource)
           ?? -1;

    internal static bool TryParseQueryParameters(
        IReadOnlyDictionary<string, StringValues> values,
        out QueryParameters parameters,
        out string? error)
    {
        error = null;
        parameters = new QueryParameters();

        if (!TryParseBoolValue(values, "returnGeometry", true, out var returnGeometry, out error))
        {
            return false;
        }

        if (!TryParseBoolValue(values, "returnIdsOnly", false, out var returnIdsOnly, out error))
        {
            return false;
        }

        if (!TryParseBoolValue(values, "returnCountOnly", false, out var returnCountOnly, out error))
        {
            return false;
        }

        if (!TryParseBoolValue(values, "returnExtentOnly", false, out var returnExtentOnly, out error))
        {
            return false;
        }

        if (!TryParseBoolValue(values, "returnDistance", false, out var returnDistance, out error))
        {
            return false;
        }

        if (!TryParseBoolValue(values, "returnCentroid", false, out var returnCentroid, out error))
        {
            return false;
        }

        if (!TryParseBoolValue(values, "returnDistinctValues", false, out var returnDistinctValues, out error))
        {
            return false;
        }

        if (!TryParseBoolValue(values, "returnZ", false, out var returnZ, out error))
        {
            return false;
        }

        if (!TryParseBoolValue(values, "returnM", false, out var returnM, out error))
        {
            return false;
        }

        if (!TryParseBoolValue(values, "returnTrueCurves", false, out var returnTrueCurves, out error))
        {
            return false;
        }

        // GSR default is true (return the truncated page); only an explicit false omits
        // the features when the limit is exceeded. The default must stay true now that the
        // flag is honored, or ordinary paginated queries would lose their features.
        if (!TryParseBoolValue(values, "returnExceededLimitFeatures", true, out var returnExceededLimitFeatures, out error))
        {
            return false;
        }

        if (!TryParseIntValue(values, "resultOffset", out var resultOffset, out error))
        {
            return false;
        }

        if (resultOffset.HasValue && resultOffset.Value < 0)
        {
            error = "resultOffset cannot be negative";
            return false;
        }

        if (!TryParseIntValue(values, "resultRecordCount", out var resultRecordCount, out error))
        {
            return false;
        }

        if (resultRecordCount.HasValue && resultRecordCount.Value < 0)
        {
            error = "resultRecordCount cannot be negative";
            return false;
        }

        if (!TryParseIntValue(values, "geometryPrecision", out var geometryPrecision, out error))
        {
            return false;
        }

        if (!TryParseIntValue(values, "nearestCount", out var nearestCount, out error))
        {
            return false;
        }

        if (!TryParseDoubleValue(values, "maxAllowableOffset", out var maxAllowableOffset, out error))
        {
            return false;
        }

        if (!TryParseDoubleValue(values, "distance", out var distance, out error))
        {
            return false;
        }

        if (!TryParseLongArray(values, "objectIds", out var objectIds, out error))
        {
            return false;
        }

        if (objectIds is { Length: > MaxQueryObjectIds })
        {
            error = $"objectIds exceeds the maximum of {MaxQueryObjectIds.ToString(CultureInfo.InvariantCulture)} values";
            return false;
        }

        if (objectIds is { Length: > 1 })
        {
            objectIds = DeduplicateObjectIds(objectIds);
        }

        var outFields = GetValueString(values, "outFields");
        if (HasEmptyCommaSeparatedToken(outFields))
        {
            error = "outFields parameter contains an empty field name";
            return false;
        }

        var defaultSr = NullIfWhiteSpace(GetValueString(values, "defaultSR"));
        var inSr = NullIfWhiteSpace(GetValueString(values, "inSR"));
        var outSr = NullIfWhiteSpace(GetValueString(values, "outSR"));
        parameters = new QueryParameters
        {
            Where = GetValueString(values, "where"),
            OutFields = NormalizeOutFields(outFields),
            OrderByFields = GetValueString(values, "orderByFields"),
            Geometry = GetValueString(values, "geometry"),
            // defaultSR stands in for whichever of inSR and outSR the request leaves out.
            InSr = inSr ?? defaultSr,
            InSrSpecified = inSr is not null || defaultSr is not null,
            OutSr = outSr ?? defaultSr,
            OutSrSpecified = outSr is not null || defaultSr is not null,
            GeometryType = GetValueString(values, "geometryType"),
            SpatialRel = NullIfWhiteSpace(GetValueString(values, "spatialRel")),
            RelationParam = NullIfWhiteSpace(GetValueString(values, "relationParam")),
            Units = GetValueString(values, "units"),
            F = GetValueString(values, "f") ?? "json",
            FormatSpecified = values.ContainsKey("f"),
            // arcgis 2.4.x serializes query(time_filter=) to the "timeFilter" query
            // parameter; accept it as an alias of "time" (explicit "time" wins).
            Time = GetValueString(values, "time") ?? GetValueString(values, "timeFilter"),
            TimeRelation = GetValueString(values, "timeRelation"),
            ReturnGeometry = returnGeometry,
            ReturnIdsOnly = returnIdsOnly,
            ReturnCountOnly = returnCountOnly,
            ReturnExtentOnly = returnExtentOnly,
            ReturnDistance = returnDistance,
            ReturnCentroid = returnCentroid,
            ReturnDistinctValues = returnDistinctValues,
            ReturnZ = returnZ,
            ReturnM = returnM,
            ReturnTrueCurves = returnTrueCurves,
            ReturnExceededLimitFeatures = returnExceededLimitFeatures,
            ResultOffset = resultOffset,
            ResultRecordCount = resultRecordCount,
            GeometryPrecision = geometryPrecision,
            NearestCount = nearestCount,
            Distance = distance,
            ObjectIds = objectIds,
            MaxAllowableOffset = maxAllowableOffset,
            ResultType = GetValueString(values, "resultType"),
            OutStatistics = GetValueString(values, "outStatistics"),
            GroupByFieldsForStatistics = GetValueString(values, "groupByFieldsForStatistics"),
            Having = NullIfWhiteSpace(GetValueString(values, "having")) ?? NullIfWhiteSpace(GetValueString(values, "havingClause")),
            SqlFormat = GetValueString(values, "sqlFormat"),
            GdbVersion = GetValueString(values, "gdbVersion"),
            QuantizationParameters = GetValueString(values, "quantizationParameters"),
            DatumTransformation = GetValueString(values, "datumTransformation"),
            CoordinateEpoch = GetValueString(values, "coordinateEpoch")
        };

        return true;
    }

    private static bool HasServiceSpatialFilterParameters(IReadOnlyDictionary<string, StringValues> values)
        => !string.IsNullOrWhiteSpace(GetValueString(values, "geometry"))
           || !string.IsNullOrWhiteSpace(GetValueString(values, "geometryType"))
           || !string.IsNullOrWhiteSpace(GetValueString(values, "spatialRel"))
           || !string.IsNullOrWhiteSpace(GetValueString(values, "relationParam"))
           || !string.IsNullOrWhiteSpace(GetValueString(values, "inSR"))
           || !string.IsNullOrWhiteSpace(GetValueString(values, "distance"))
           || !string.IsNullOrWhiteSpace(GetValueString(values, "units"))
           || !string.IsNullOrWhiteSpace(GetValueString(values, "nearestCount"))
           || !string.IsNullOrWhiteSpace(GetValueString(values, "returnDistance"));

    private static void StripServiceSpatialFilterParameters(Dictionary<string, StringValues> values)
    {
        values.Remove("geometry");
        values.Remove("geometryType");
        values.Remove("spatialRel");
        values.Remove("relationParam");
        values.Remove("inSR");
        values.Remove("distance");
        values.Remove("units");
        values.Remove("nearestCount");
        values.Remove("returnDistance");
    }

    [Flags]
    private enum ServiceLayerFilterStrip
    {
        None = 0,
        Spatial = 1,
        Temporal = 2
    }

    private readonly record struct ServiceLayerQueryAdjustment(
        QueryParameters BaseParameters,
        Dictionary<string, StringValues> BaseValues,
        MetadataV2Object Resource);

    private static IResult? ValidateServiceSpatialAndTemporalSyntax(HttpContext context, QueryParameters queryParams)
    {
        if (!string.IsNullOrWhiteSpace(queryParams.Geometry) &&
            !GeoServicesGeometryParser.TryParseGeoServicesGeometry(queryParams.Geometry, queryParams.GeometryType, out _, out var geometryError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                ErrorMessages.Validation.InvalidGeometryParameter,
                [geometryError ?? "Geometry parameter is invalid."]);
        }

        if (string.IsNullOrWhiteSpace(queryParams.Time))
        {
            return null;
        }

        if (!GeoServicesTemporalQueryBuilder.TryParseTimeParameter(queryParams.Time, out _, out _))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [$"Invalid time parameter format: {queryParams.Time}"]);
        }

        try
        {
            _ = GeoServicesTemporalQueryBuilder.ParseTimeRelation(queryParams.TimeRelation);
            return null;
        }
        catch (ArgumentException ex)
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Invalid query parameters", [ex.Message]);
        }
    }

    private static (QueryParameters? Params, IResult? Error) BuildServiceLayerQueryParameters(
        HttpContext context,
        ServiceLayerQueryAdjustment adjustment,
        LayerDefEntry? layerDef)
    {
        var hasLayerWhere = !string.IsNullOrWhiteSpace(layerDef?.Where);
        var hasLayerOutFields = !string.IsNullOrWhiteSpace(layerDef?.OutFields);
        var strip = ServiceLayerFilterStrip.None;
        if ((adjustment.Resource.Type == MetadataV2ObjectType.Table || !adjustment.Resource.HasGeometry())
            && HasServiceSpatialFilterParameters(adjustment.BaseValues))
        {
            strip |= ServiceLayerFilterStrip.Spatial;
        }

        if (!TemporalExtentHelpers.TryResolveOptInTemporalFieldsV2(adjustment.Resource, out _)
            && HasServiceTemporalFilterParameters(adjustment.BaseValues))
        {
            strip |= ServiceLayerFilterStrip.Temporal;
        }

        if (!hasLayerWhere && !hasLayerOutFields && strip == ServiceLayerFilterStrip.None)
        {
            return (adjustment.BaseParameters, null);
        }

        var values = new Dictionary<string, StringValues>(adjustment.BaseValues, StringComparer.OrdinalIgnoreCase);
        ApplyServiceLayerQueryOverrides(values, layerDef, strip);
        if (TryParseQueryParameters(values, out var parsed, out var parseError))
        {
            return (parsed, null);
        }

        return (null, StandardErrorHelpers.CreateBadRequest(context,
            "Invalid query parameters",
            [parseError ?? "Invalid layerDefs parameter."]));
    }

    private static void ApplyServiceLayerQueryOverrides(
        Dictionary<string, StringValues> values,
        LayerDefEntry? layerDef,
        ServiceLayerFilterStrip strip)
    {
        if (!string.IsNullOrWhiteSpace(layerDef?.Where))
        {
            var requestWhere = GetValueString(values, "where");
            values["where"] = string.IsNullOrWhiteSpace(requestWhere)
                ? layerDef.Value.Where!
                : $"({requestWhere}) AND ({layerDef.Value.Where})";
        }

        if (!string.IsNullOrWhiteSpace(layerDef?.OutFields))
        {
            values["outFields"] = layerDef.Value.OutFields!;
        }

        if (strip.HasFlag(ServiceLayerFilterStrip.Spatial))
        {
            StripServiceSpatialFilterParameters(values);
        }

        if (strip.HasFlag(ServiceLayerFilterStrip.Temporal))
        {
            StripServiceTemporalFilterParameters(values);
        }
    }

    private static bool HasServiceTemporalFilterParameters(IReadOnlyDictionary<string, StringValues> values)
        => !string.IsNullOrWhiteSpace(GetValueString(values, "time"))
           || !string.IsNullOrWhiteSpace(GetValueString(values, "timeFilter"))
           || !string.IsNullOrWhiteSpace(GetValueString(values, "timeRelation"));

    private static void StripServiceTemporalFilterParameters(Dictionary<string, StringValues> values)
    {
        values.Remove("time");
        values.Remove("timeFilter");
        values.Remove("timeRelation");
    }

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string? NormalizeOutFields(string? outFields)
    {
        if (string.IsNullOrWhiteSpace(outFields))
        {
            return null;
        }

        var tokens = outFields.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return null;
        }

        if (tokens.Any(token => token.Equals("*", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return string.Join(',', tokens);
    }

    private static bool HasEmptyCommaSeparatedToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Split(',', StringSplitOptions.None).Any(token => token.Trim().Length == 0);
    }
}
