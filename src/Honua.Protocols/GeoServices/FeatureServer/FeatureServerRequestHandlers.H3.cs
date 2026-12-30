// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Tiles.Services;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Validation;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static async Task<IResult> HandleQueryH3Get(
        string serviceId,
        int layerId,
        HttpContext context)
    {
        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        if (!TryValidateAllowedParameters(context.Request.Query, queryValidator, AllowedQueryParameters.QueryH3, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        var values = ToCaseInsensitiveDictionary(context.Request.Query);
        return await HandleQueryH3Core(serviceId, layerId, values, context);
    }

    private static async Task<IResult> HandleQueryH3Post(
        string serviceId,
        int layerId,
        HttpContext context)
    {
        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        if (!TryValidateAllowedParameters(context.Request.Query, queryValidator, AllowedQueryParameters.QueryH3, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var (values, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (values == null)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid request body",
                [readError ?? "Invalid request body."]);
        }

        if (!TryValidateAllowedParameters(values, queryValidator, AllowedQueryParameters.QueryH3, out error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        return await HandleQueryH3Core(serviceId, layerId, values, context);
    }

    private static async Task<IResult> HandleQueryH3Core(
        string serviceName,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.queryH3");
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.FeatureServer);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "queryH3");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceName);
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);

        var cancellationToken = GetTimeoutAwareCancellationToken(context);

        // Parse resolution (required) — validate input before checking server capabilities
        var resolutionStr = GetValueString(values, "resolution");
        if (!TryParseH3Resolution(resolutionStr, out var resolution))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "resolution parameter is required",
                [$"resolution must be an integer between {H3AggregationQuery.MinResolution} and {H3AggregationQuery.MaxResolution}."]);
        }

        if (resolution < H3AggregationQuery.MinResolution || resolution > H3AggregationQuery.MaxResolution)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid resolution",
                [$"resolution must be between {H3AggregationQuery.MinResolution} and {H3AggregationQuery.MaxResolution}."]);
        }

        activity?.SetTag("h3.resolution", resolution);

        // Parse optional kRingDistance — validate all client inputs before checking
        // server capabilities so clients get actionable 400 errors first
        int? kRingDistance = null;
        var kRingStr = GetValueString(values, "kRingDistance");
        if (!string.IsNullOrWhiteSpace(kRingStr))
        {
            if (!int.TryParse(kRingStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kRing) || kRing < 0)
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid kRingDistance",
                    ["kRingDistance must be a non-negative integer."]);
            }

            if (kRing > H3AggregationQuery.MaxKRingDistance)
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid kRingDistance",
                    [$"kRingDistance must not exceed {H3AggregationQuery.MaxKRingDistance}."]);
            }

            kRingDistance = kRing;
        }

        // Parse optional outStatistics
        ImmutableArray<StatisticDefinition>? outStatistics = null;
        var outStatsJson = GetValueString(values, "outStatistics");
        if (!string.IsNullOrWhiteSpace(outStatsJson))
        {
            // POST bodies with native JSON arrays are flattened by TryReadRequestValuesAsync
            // into comma-separated StringValues; re-wrap as a JSON array for TryParseOutStatistics
            if (!outStatsJson.TrimStart().StartsWith('['))
            {
                outStatsJson = $"[{outStatsJson}]";
            }

            if (!TryParseOutStatistics(outStatsJson, out var outStats, out var statsError))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid outStatistics parameter",
                    [statsError ?? "outStatistics must be valid JSON."]);
            }

            outStatistics = outStats;
        }

        // Validate service/layer access
        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var validationResult = await FeatureServerResourceValidationHelpers.ValidateServiceLayerV2Async(
            resourceValidator,
            serviceName,
            layerId,
            context,
            logger: null,
            cancellationToken: cancellationToken);
        if (!validationResult.IsValid)
        {
            return validationResult.ErrorResult!;
        }

        var service = validationResult.Service!;
        var publication = validationResult.Publication!;
        var resource = validationResult.Resource!;
        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, AuthorizationOperation.Query, service, cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return accessError;
        }

        var callerResource = await HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false);
        if (outStatistics is { IsDefaultOrEmpty: false } stats)
        {
            if (!TryValidateStatisticsFields(callerResource, stats, out var statsFieldError))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid outStatistics parameter",
                    [statsFieldError ?? "outStatistics references an unknown field."]);
            }

            outStatistics = BindToSchemaFields(callerResource, stats);
        }

        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var storageLayerId = snapshot.ResolveStorageLayerId(publication)
            ?? snapshot.ResolveStorageLayerId(resource)
            ?? publication.LayerIndex;
        if (storageLayerId is null)
        {
            return StandardErrorHelpers.CreateNotFound(
                context,
                $"Layer '{resource.Metadata.Name ?? layerId.ToString(CultureInfo.InvariantCulture)}' is not bound to a storage layer.");
        }

        var entitlementError = LicenseGate.RequireEntitlement(
            context,
            FeatureCatalog.H3AnalyticsKey,
            "H3 spatial aggregation");
        if (entitlementError is not null)
        {
            return entitlementError;
        }

        // Check h3-pg extension availability
        var h3Error = TileFeatureProviderResolver.RequiresRouting(snapshot, publication)
            ? null
            : await H3CapabilityHelpers.ValidateH3AvailabilityAsync(context, cancellationToken);
        if (h3Error is not null)
        {
            return h3Error;
        }

        var where = GetValueString(values, "where");
        var (sqlFilter, whereError) = TranslateCallerWhere(context, callerResource, where);
        if (whereError != null)
        {
            return whereError;
        }

        var featureQuery = new FeatureQuery
        {
            Where = where,
            SqlFilter = sqlFilter,
            SpatialReferenceSrid = resource.ReadSrid() ?? SpatialReference.WGS84.Srid
        };

        var fallbackReader = context.RequestServices.GetRequiredService<IFeatureReader>();
        var featureReader = await new TileFeatureProviderResolver(
            context.RequestServices.GetService<FeatureProviderQueryRouter>()).ResolveFeatureReaderAsync(
                snapshot,
                service,
                resource,
                publication,
                storageLayerId.Value,
                fallbackReader,
                cancellationToken).ConfigureAwait(false);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
        var queryLimits = EffectiveLimits.For(context.RequestServices).Query;
        if (HasSpatialAggregationSummaries(values))
        {
            SpatialAggregationResultResponse? summaryResponse;
            IResult? summaryError;
            try
            {
                (summaryResponse, summaryError) = await HandleSpatialAggregationSummaryQueryAsync(
                    context,
                    values,
                    serviceName,
                    layerId,
                    callerResource,
                    storageLayerId.Value,
                    featureReader,
                    featureQuery,
                    resolution,
                    kRingDistance,
                    queryLimits.MaxH3CellsPerQuery,
                    cancellationToken);
            }
            catch (NotSupportedException)
            {
                return StandardErrorHelpers.CreateNotImplemented(
                    context,
                    "H3 aggregation is not supported by the configured feature provider for this layer.");
            }

            if (summaryError is not null)
            {
                return summaryError;
            }

            return Results.Json(
                summaryResponse!,
                FeatureServerJsonContext.Default.SpatialAggregationResultResponse,
                contentType: "application/json");
        }

        var maxCells = queryLimits.MaxH3CellsPerQuery;
        var h3Query = new H3AggregationQuery
        {
            Resolution = resolution,
            KRingDistance = kRingDistance,
            OutStatistics = outStatistics,
            MaxCells = maxCells > 0 && maxCells < int.MaxValue ? maxCells + 1 : maxCells
        };

        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows;
        try
        {
            rows = await featureReader.QueryH3Async(storageLayerId.Value, featureQuery, h3Query, cancellationToken);
        }
        catch (NotSupportedException)
        {
            return StandardErrorHelpers.CreateNotImplemented(
                context,
                "H3 aggregation is not supported by the configured feature provider for this layer.");
        }

        var exceededTransferLimit = maxCells > 0 && rows.Count > maxCells;
        var boundedRows = exceededTransferLimit ? rows.Take(maxCells) : rows;
        var responseFeatures = boundedRows.Select(row =>
        {
            var attributes = new Dictionary<string, object?>(row);
            GeoServicesGeometry? geometry = null;

            // Extract cellGeometry (GeoJSON Polygon) and convert to GSR Rings format.
            // H3 boundaries are always WGS 84 Polygons, so coordinates map directly.
            if (attributes.Remove("cellGeometry", out var cellGeoJson) && cellGeoJson is string geoJsonStr)
            {
                geometry = TryParseH3CellGeometry(geoJsonStr);
                if (geometry == null)
                {
                    // Parsing failed — preserve as attribute so the data is not silently lost
                    attributes["cellGeometry"] = cellGeoJson;
                }
            }

            return new GeoServicesFeature
            {
                Attributes = attributes,
                Geometry = geometry,
                IncludeGeometry = true
            };
        }).ToArray();

        var response = new QueryResponse
        {
            Features = responseFeatures,
            ExceededTransferLimit = exceededTransferLimit
        };

        return Results.Json(response, FeatureServerJsonContext.Default.QueryResponse, contentType: "application/json");
    }

    private static async Task<IResult> HandleH3Tile(
        int layerId,
        int z,
        int x,
        int y,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.h3Tile");
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);
        activity?.SetTag("tile.z", z);
        activity?.SetTag("tile.x", x);
        activity?.SetTag("tile.y", y);

        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        if (!TryValidateAllowedParameters(context.Request.Query, queryValidator, AllowedQueryParameters.H3Tiles, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        var tileOptions = context.RequestServices.GetRequiredService<IOptions<TileOptions>>().Value;
        var tileLimits = context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>().Value.Tiles;
        if (z < tileLimits.MinTileZoom || z > tileLimits.MaxTileZoom)
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                $"Zoom level {z} is outside supported range",
                [$"Supported zoom range is {tileLimits.MinTileZoom}-{tileLimits.MaxTileZoom}"]);
        }

        if (!TileMath.ValidateTileCoordinates(x, y, z))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                $"Invalid tile coordinates: x={x}, y={y}, z={z}");
        }

        // Parse resolution (default from zoom level)
        var queryValues = ToCaseInsensitiveDictionary(context.Request.Query);
        var resolutionStr = GetValueString(queryValues, "resolution");
        int resolution;
        if (!string.IsNullOrWhiteSpace(resolutionStr))
        {
            if (!int.TryParse(resolutionStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out resolution) ||
                resolution < H3AggregationQuery.MinResolution || resolution > H3AggregationQuery.MaxResolution)
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid resolution",
                    [$"resolution must be between {H3AggregationQuery.MinResolution} and {H3AggregationQuery.MaxResolution}."]);
            }
        }
        else
        {
            // Default zoom-to-resolution mapping
            resolution = ZoomToH3Resolution(z);
        }

        activity?.SetTag("h3.resolution", resolution);

        // Validate layer access before checking server capabilities. /tiles is not a GSR
        // protocol surface: layer-not-found must be a real HTTP 404 with
        // a problem+json body, not the GeoServices 200-envelope path-based classification
        // would otherwise apply to any /tiles/* route.
        var layerValidation = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId,
            LayerValidationHelpers.ValidationProtocol.ProblemJson,
            requiredProtocol: FeatureServerProtocolName,
            cancellationToken: cancellationToken);
        if (!layerValidation.IsValid)
        {
            return layerValidation.ErrorResult!;
        }
        var publication = layerValidation.Publication!;
        var resource = layerValidation.Resource!;
        var service = layerValidation.Service!;
        var serviceName = service.Metadata.Name;

        var (callerResource, maskError) = await TryHideH3MaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false);
        if (callerResource is null)
        {
            return maskError!;
        }

        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var storageLayerId = snapshot.ResolveStorageLayerId(publication)
            ?? snapshot.ResolveStorageLayerId(resource)
            ?? publication.LayerIndex;
        if (storageLayerId is null || TileFeatureProviderResolver.NumberLeadsToAnotherDataset(snapshot, publication, resource))
        {
            return ProblemDetailsHelpers.CreateProblem(
                context,
                "about:blank",
                StatusCodes.Status404NotFound,
                "Not Found",
                $"Layer '{resource.Metadata.Name ?? layerId.ToString(CultureInfo.InvariantCulture)}' is not bound to a storage layer.");
        }

        var entitlementError = LicenseGate.RequireEntitlement(
            context,
            FeatureCatalog.H3AnalyticsKey,
            "H3 spatial aggregation");
        if (entitlementError is not null)
        {
            return entitlementError;
        }

        // Check h3-pg extension availability (after auth, consistent with HandleQueryH3Core)
        var h3Error = TileFeatureProviderResolver.RequiresRouting(snapshot, publication)
            ? null
            : await H3CapabilityHelpers.ValidateH3AvailabilityAsync(context, cancellationToken);
        if (h3Error is not null)
        {
            return h3Error;
        }

        var (tileQuery, tileQueryError) = await TryBuildH3TileQueryAsync(
            context, TileLayerSource.For(snapshot, publication, callerResource), GetValueString(queryValues, "where")).ConfigureAwait(false);
        if (tileQuery is null)
        {
            return tileQueryError!;
        }

        var fallbackProvider = context.RequestServices.GetRequiredService<ITileProvider>();
        var providerResolution = await new TileFeatureProviderResolver(
            context.RequestServices.GetService<FeatureProviderQueryRouter>()).ResolveTileProviderAsync(
                new MetadataV2ServiceLayerTriple(service, publication, callerResource) { Snapshot = snapshot, StorageLayerId = storageLayerId.Value },
                fallbackProvider,
                cancellationToken).ConfigureAwait(false);
        if (providerResolution.Provider is null)
        {
            return ProblemDetailsHelpers.CreateProblem(
                context,
                "about:blank",
                StatusCodes.Status501NotImplemented,
                "Not Implemented",
                $"Layer '{resource.Metadata.Name}' is backed by data provider '{providerResolution.UnsupportedProviderName}', " +
                "which does not support H3 vector tile generation.");
        }

        using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
        byte[]? tileData;
        try
        {
            tileData = await providerResolution.Provider.GetH3MvtTileAsync(
                storageLayerId.Value,
                x,
                y,
                z,
                resolution,
                tileQuery.Value,
                tileOptions,
                tileLimits,
                cancellationToken);
        }
        catch (ResourceAccessDeniedException)
        {
            return CreateH3ForbiddenResult(context);
        }
        catch (Honua.Core.Exceptions.TileSizeLimitExceededException)
        {
            return StandardErrorHelpers.CreatePayloadTooLarge(context,
                new Honua.Core.Exceptions.TileSizeLimitExceededException().Message);
        }
        catch (NotSupportedException)
        {
            return ProblemDetailsHelpers.CreateProblem(
                context,
                "about:blank",
                StatusCodes.Status501NotImplemented,
                "Not Implemented",
                "H3 vector tiles are not supported by the configured feature provider for this layer.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (tileData?.LongLength > tileLimits.MaxTileSize)
        {
            return StandardErrorHelpers.CreatePayloadTooLarge(context,
                new Honua.Core.Exceptions.TileSizeLimitExceededException().Message);
        }

        VectorTileExecution.UseTilesetLifetime(
            context,
            tileOptions,
            FeatureServerProtocolName,
            serviceName,
            storageLayerId.Value,
            "H3");

        if (tileData == null || tileData.Length == 0)
        {
            return Results.NoContent();
        }

        return Results.Bytes(tileData, "application/vnd.mapbox-vector-tile");
    }

    private static int ZoomToH3Resolution(int zoom) => zoom switch
    {
        <= 2 => 1,
        3 => 2,
        4 => 3,
        5 => 3,
        6 => 4,
        7 => 4,
        8 => 5,
        9 => 5,
        10 => 6,
        11 => 7,
        12 => 7,
        13 => 8,
        14 => 9,
        15 => 9,
        16 => 10,
        17 => 11,
        18 => 11,
        _ => 12
    };

    private static bool TryParseH3Resolution(string? rawResolution, out int resolution)
    {
        resolution = default;
        if (string.IsNullOrWhiteSpace(rawResolution))
        {
            return false;
        }

        if (int.TryParse(rawResolution, NumberStyles.Integer, CultureInfo.InvariantCulture, out resolution))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(rawResolution);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("indexResolution", out var indexResolution))
            {
                return false;
            }

            if (indexResolution.ValueKind == JsonValueKind.Number &&
                indexResolution.TryGetInt32(out resolution))
            {
                return true;
            }

            if (indexResolution.ValueKind == JsonValueKind.String &&
                int.TryParse(indexResolution.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out resolution))
            {
                return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static GeoServicesGeometry? TryParseH3CellGeometry(string geoJsonStr)
    {
        try
        {
            using var doc = JsonDocument.Parse(geoJsonStr);
            var root = doc.RootElement;

            if (!root.TryGetProperty("coordinates", out var coordinates))
            {
                return null;
            }

            // GeoJSON Polygon coordinates: [[[lng, lat], ...], ...] → GSR Rings: double[][][]
            var ringsCount = coordinates.GetArrayLength();
            var rings = new double[ringsCount][][];
            for (var r = 0; r < ringsCount; r++)
            {
                var ring = coordinates[r];
                var pointCount = ring.GetArrayLength();
                var points = new double[pointCount][];
                for (var p = 0; p < pointCount; p++)
                {
                    var point = ring[p];
                    points[p] = point.GetArrayLength() switch
                    {
                        >= 3 => [point[0].GetDouble(), point[1].GetDouble(), point[2].GetDouble()],
                        _ => [point[0].GetDouble(), point[1].GetDouble()]
                    };
                }
                rings[r] = points;
            }

            return new GeoServicesGeometry
            {
                Rings = rings,
                SpatialReference = new GeoServicesSpatialReference { Wkid = 4326 }
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IResult CreateH3ForbiddenResult(HttpContext context)
        => ProblemDetailsHelpers.CreateProblem(
            context,
            "about:blank",
            StatusCodes.Status403Forbidden,
            "Forbidden",
            AccessPolicyHelpers.AccessForbiddenMessage);

    private static async Task<(MetadataV2Object? Resource, IResult? Error)> TryHideH3MaskedFieldsAsync(
        HttpContext context, MetadataV2Object resource, CancellationToken cancellationToken)
    {
        try
        {
            return (await HideMaskedFieldsAsync(context, resource, cancellationToken).ConfigureAwait(false), null);
        }
        catch (ResourceAccessDeniedException)
        {
            return (null, CreateH3ForbiddenResult(context));
        }
    }

    private static async Task<(VectorTileQuery? Query, IResult? Error)> TryBuildH3TileQueryAsync(
        HttpContext context, TileLayerSource source, string? where)
    {
        var (sqlFilter, whereError) = TranslateCallerWhere(context, source.Resource, where);
        if (whereError is not null)
        {
            return (null, whereError);
        }

        var rawQuery = new FeatureQuery
        {
            Where = where,
            SqlFilter = sqlFilter,
            SpatialReferenceSrid = source.Resource.ReadSrid() ?? SpatialReference.WGS84.Srid
        };
        VectorTileQuery tileQuery;
        try
        {
            tileQuery = await VectorTileQuery.ForLayerAsync(context, source, rawQuery).ConfigureAwait(false);
        }
        catch (ResourceAccessDeniedException)
        {
            return (null, CreateH3ForbiddenResult(context));
        }

        return tileQuery.IsRefused
            ? (null, StandardErrorHelpers.CreateBadRequest(
                context, "Invalid query parameters", ["The request references a field that is not available."]))
            : (tileQuery, null);
    }
}
