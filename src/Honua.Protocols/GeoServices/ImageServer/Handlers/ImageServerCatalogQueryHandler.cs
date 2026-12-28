// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Query;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

// Catalog query returns features in the FeatureServer query envelope.
internal sealed class ImageServerCatalogQueryHandler
{
    private const int MaxRecordCount = 1000;

    private const int DefaultRecordCount = MaxRecordCount;

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IImageServerCatalogReader _catalogReader;
    private readonly IFieldMaskSource _fieldMaskSource;
    private readonly ILogger<ImageServerCatalogQueryHandler> _logger;

    public ImageServerCatalogQueryHandler(
        IMetadataV2GraphProvider graphProvider,
        IImageServerCatalogReader catalogReader,
        IFieldMaskSource fieldMaskSource,
        ILogger<ImageServerCatalogQueryHandler> logger)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _catalogReader = catalogReader ?? throw new ArgumentNullException(nameof(catalogReader));
        _fieldMaskSource = fieldMaskSource ?? throw new ArgumentNullException(nameof(fieldMaskSource));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IResult> QueryCatalogAsync(
        HttpContext context,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        CancellationToken cancellationToken)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "query-catalog",
            HonuaTelemetry.Protocols.ImageServer,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "query-catalog");

        try
        {
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context) is not { } resolved)
            {
                ImageServerLog.LayerNotFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
            }

            var limits = EffectiveLimits.For(context.RequestServices);
            var parseLimits = new CatalogQueryParseLimits(
                GeoServicesGeometryConverter.ResolveConfiguredCurveVertexBudget(context.RequestServices),
                limits?.MaxPageSize is > 0 ? limits.MaxPageSize : MaxRecordCount,
                limits?.Query.MaxRecordCount is > 0
                    ? limits.Query.MaxRecordCount
                    : ImageServerCatalogReader.DefaultMaxInMemoryScanLimit);
            var (query, parseError) = ParseQuery(values, parseLimits);
            if (query is null)
            {
                ImageServerLog.InvalidCatalogQueryParameters(_logger, layerId, parseError ?? "Invalid query parameter.");
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    parseError ?? "Invalid query parameter.");
            }

            var maskResource = resolved.Resource
                ?? throw new InvalidOperationException("ImageServer resource metadata is unavailable.");
            var maskedFields = await _fieldMaskSource.ResolveAsync(maskResource, cancellationToken).ConfigureAwait(false);
            query.EnforcedMaskedFields = maskedFields;
            try
            {
                ImageServerCatalogSecurity.Validate(query, maskedFields);
            }
            catch (ImageServerCatalogFilterException)
            {
                return StandardErrorHelpers.CreateBadRequest(context, "Invalid ImageServer catalog query filter.");
            }

            var editionError = ImageServerMosaicHelpers.RequireTemporalMosaicAccess(context, query.Time);
            if (editionError != null)
            {
                return editionError;
            }

            ImageServerCatalogPage page;
            try
            {
                page = await _catalogReader.ReadAsync(layerId, query, cancellationToken);
            }
            catch (ImageServerCatalogScanLimitException ex)
            {
                return StandardErrorHelpers.CreateBadRequest(context, ex.Message);
            }
            catch (ImageServerCatalogFilterException ex)
            {
                ImageServerLog.InvalidCatalogQueryParameters(_logger, layerId, ex.Message);
                return StandardErrorHelpers.CreateBadRequest(context, "Invalid ImageServer catalog query filter.");
            }

            ImageServerLog.CatalogQueryCompleted(_logger, layerId, page.Items.Count, page.TotalCount);

            // Emit read-bounding + provider-duration telemetry (no SQL is ever attached), so the
            // catalog pushdown's rows-scanned vs rows-returned ratio is observable per request.
            scope.WithTag(HonuaTelemetry.Tags.RowsScanned, page.RowsScanned);
            scope.WithTag(HonuaTelemetry.Tags.RowsReturned, page.RowsReturned);
            scope.WithTag(HonuaTelemetry.Tags.ProviderDurationMs, page.ProviderDuration.TotalMilliseconds);
            scope.SetSuccess(page.Items.Count);

            return BuildResponse(page, query, maskedFields);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImageServerLog.CatalogQueryFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while querying the raster catalog.");
        }
    }

    public async Task<IResult> GetCatalogItemAsync(
        HttpContext context,
        int layerId,
        long rasterId,
        CancellationToken cancellationToken)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "get-catalog-item",
            HonuaTelemetry.Protocols.ImageServer,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "get-catalog-item");

        try
        {
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context) is not { } resolved)
            {
                ImageServerLog.LayerNotFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
            }

            var resource = resolved.Resource
                ?? throw new InvalidOperationException("ImageServer resource metadata is unavailable.");
            var maskedFields = await _fieldMaskSource.ResolveAsync(resource, cancellationToken).ConfigureAwait(false);
            var query = new ImageServerCatalogQuery
            {
                EnforcedMaskedFields = maskedFields,
                ObjectIds = [rasterId],
                Limit = 1,
                ReturnGeometry = true,
            };
            var page = await _catalogReader.ReadAsync(layerId, query, cancellationToken).ConfigureAwait(false);
            var item = page.Items.SingleOrDefault();
            if (item is null)
            {
                return StandardErrorHelpers.CreateNotFound(context, $"Raster catalog item {rasterId} not found.");
            }

            var feature = BuildFeature(item, query, maskedFields);

            scope.SetSuccess(1);
            return Results.Json(feature, ImageServerJsonContext.Default.CatalogQueryFeature);
        }
        catch (ImageServerCatalogFilterException)
        {
            return StandardErrorHelpers.CreateBadRequest(context, "The raster catalog item is addressed by a masked catalog field.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImageServerLog.CatalogQueryFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                "An error occurred while retrieving the raster catalog item.");
        }
    }

    private readonly record struct CatalogQueryParseLimits(
        int MaxCurveVertices,
        int MaxRecordCount,
        int MaxScanLimit);

    private static (ImageServerCatalogQuery? Query, string? Error) ParseQuery(
        IReadOnlyDictionary<string, StringValues> values,
        CatalogQueryParseLimits limits)
    {
        var maxCurveVertices = limits.MaxCurveVertices;
        var maxRecordCount = limits.MaxRecordCount;
        var maxScanLimit = limits.MaxScanLimit;

        var format = ImageServerRequestValues.GetString(values, "f");
        if (!IsSupportedFormat(format))
        {
            return (null, "Only JSON format is supported. Use f=json or f=pjson.");
        }

        var where = ImageServerRequestValues.GetString(values, "where");
        if (where is { Length: > 2000 })
        {
            return (null, "where clause exceeds the maximum length of 2000 characters.");
        }

        var (objectIds, objectIdsError) = ParseObjectIds(ImageServerRequestValues.GetString(values, "objectIds"));
        if (objectIdsError is not null)
        {
            return (null, objectIdsError);
        }

        var outSr = ImageServerRequestValues.GetString(values, "outSR");
        int? outputSrid = null;
        if (!string.IsNullOrWhiteSpace(outSr))
        {
            outputSrid = SpatialReferenceHelpers.TryParseSrid(outSr);
            if (!outputSrid.HasValue)
            {
                return (null, $"Invalid outSR '{outSr}'.");
            }
        }

        if (!ImageServerMosaicHelpers.TryParseTime(ImageServerRequestValues.GetString(values, "time"), out var time, out var timeStart, out var timeError))
        {
            return (null, timeError);
        }

        if (!TryParseSpatialFilter(values, maxCurveVertices, out var spatialFilter, out var spatialError))
        {
            return (null, spatialError);
        }

        if (!TryParseInt(ImageServerRequestValues.GetString(values, "resultOffset"), out var offset, defaultValue: 0) || offset < 0)
        {
            return (null, "resultOffset must be a non-negative integer.");
        }

        if (!TryParseInt(ImageServerRequestValues.GetString(values, "resultRecordCount"), out var limit, defaultValue: Math.Min(DefaultRecordCount, maxRecordCount)) || limit <= 0)
        {
            return (null, "resultRecordCount must be a positive integer.");
        }

        if (limit > maxRecordCount)
        {
            limit = maxRecordCount;
        }

        var returnGeometry = ParseBool(ImageServerRequestValues.GetString(values, "returnGeometry"), defaultValue: true);
        var returnIdsOnly = ParseBool(ImageServerRequestValues.GetString(values, "returnIdsOnly"), defaultValue: false);
        var returnCountOnly = ParseBool(ImageServerRequestValues.GetString(values, "returnCountOnly"), defaultValue: false);
        var returnExtentOnly = ParseBool(ImageServerRequestValues.GetString(values, "returnExtentOnly"), defaultValue: false);

        if (!TryParseOrderByFields(ImageServerRequestValues.GetString(values, "orderByFields"), out var orderBy, out var orderError))
        {
            return (null, orderError);
        }

        if (!TryParseOutFields(ImageServerRequestValues.GetString(values, "outFields"), out var outFields, out var outFieldsError))
        {
            return (null, outFieldsError);
        }

        return (new ImageServerCatalogQuery
        {
            Where = where,
            ObjectIds = objectIds,
            OutputSrid = outputSrid,
            SpatialFilter = spatialFilter,
            Time = time,
            TimeStart = timeStart,
            Offset = offset,
            Limit = limit,
            MaxScanLimit = maxScanLimit,
            OrderBy = orderBy,
            OutFields = outFields,
            ReturnGeometry = returnGeometry,
            ReturnIdsOnly = returnIdsOnly,
            ReturnCountOnly = returnCountOnly,
            ReturnExtentOnly = returnExtentOnly,
        }, null);
    }

    private static bool TryParseSpatialFilter(
        IReadOnlyDictionary<string, StringValues> values,
        int maxCurveVertices,
        out ImageServerCatalogSpatialFilter? spatialFilter,
        out string? error)
    {
        spatialFilter = null;
        error = null;

        var geometry = ImageServerRequestValues.GetString(values, "geometry");
        if (string.IsNullOrWhiteSpace(geometry))
        {
            // geometryType/inSR/spatialRel without a geometry are no-ops, mirroring ArcGIS.
            return true;
        }

        var geometryType = ImageServerRequestValues.GetString(values, "geometryType");
        if (!string.IsNullOrWhiteSpace(geometryType) && !IsSupportedSpatialFilterGeometryType(geometryType))
        {
            error = $"Unsupported geometryType '{geometryType}'. Supported: esriGeometryEnvelope, esriGeometryPolygon, esriGeometryPoint, esriGeometryMultipoint, esriGeometryPolyline.";
            return false;
        }

        var spatialRelRaw = ImageServerRequestValues.GetString(values, "spatialRel");
        if (!IsSupportedSpatialRelationship(spatialRelRaw, out var spatialRelError))
        {
            error = spatialRelError;
            return false;
        }

        var normalizedGeometry = NormalizeGeometryInput(geometry, geometryType);
        if (!ImageServerGeometryHelpers.TryGetEnvelope(normalizedGeometry, out var envelope, out var geometryError))
        {
            error = geometryError ?? "Invalid geometry.";
            return false;
        }

        var inSrRaw = ImageServerRequestValues.GetString(values, "inSR");
        int? inSrid = null;
        if (!string.IsNullOrWhiteSpace(inSrRaw))
        {
            inSrid = SpatialReferenceHelpers.TryParseSrid(inSrRaw);
            if (!inSrid.HasValue)
            {
                error = $"Invalid inSR '{inSrRaw}'.";
                return false;
            }
        }

        // Precedence: explicit inSR, then the geometry's embedded spatialReference.
        var filterSrid = inSrid ?? envelope.Srid;

        // Decide envelope-only vs exact. An explicit envelope-intersects request or an intersects
        // check against an envelope-shaped geometry stays bbox-only; any other relationship
        // converts the geometry to WKB so the provider applies the exact predicate.
        var relation = MapSpatialRelation(spatialRelRaw);
        var useEnvelopeOnly = relation == RasterCatalogSpatialRelation.EnvelopeIntersects ||
            (relation == RasterCatalogSpatialRelation.Intersects && IsEnvelopeShaped(normalizedGeometry));
        byte[]? exactGeometry = null;
        if (!useEnvelopeOnly)
        {
            if (!TryConvertGeometryToWkb(normalizedGeometry, filterSrid, maxCurveVertices, out exactGeometry, out var wkbError))
            {
                error = wkbError;
                return false;
            }
        }
        else
        {
            relation = RasterCatalogSpatialRelation.EnvelopeIntersects;
        }

        spatialFilter = new ImageServerCatalogSpatialFilter(
            envelope.XMin, envelope.YMin, envelope.XMax, envelope.YMax, filterSrid, exactGeometry, relation);
        return true;
    }

    private static RasterCatalogSpatialRelation MapSpatialRelation(string? spatialRel)
        => spatialRel?.ToLowerInvariant() switch
        {
            "esrispatialrelenvelopeintersects" => RasterCatalogSpatialRelation.EnvelopeIntersects,
            "esrispatialrelcontains" => RasterCatalogSpatialRelation.Contains,
            "esrispatialrelwithin" => RasterCatalogSpatialRelation.Within,
            "esrispatialreloverlaps" => RasterCatalogSpatialRelation.Overlaps,
            _ => RasterCatalogSpatialRelation.Intersects,
        };

    private static bool IsEnvelopeShaped(string geometryJson)
    {
        try
        {
            using var document = JsonDocument.Parse(geometryJson);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   root.TryGetProperty("xmin", out _) &&
                   root.TryGetProperty("ymin", out _) &&
                   root.TryGetProperty("xmax", out _) &&
                   root.TryGetProperty("ymax", out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryConvertGeometryToWkb(
        string geometryJson,
        int? filterSrid,
        int maxCurveVertices,
        out byte[]? wkb,
        out string? error)
    {
        wkb = null;
        error = null;

        GeoServicesGeometry? geometry;
        try
        {
            geometry = JsonSerializer.Deserialize(geometryJson, FeatureServerJsonContext.Default.GeoServicesGeometry);
        }
        catch (JsonException)
        {
            error = "geometry must be valid JSON.";
            return false;
        }

        if (geometry is null)
        {
            error = "Invalid geometry.";
            return false;
        }

        try
        {
            wkb = GeoServicesGeometryConverter.ConvertGeoServicesGeometryToWkb(geometry, filterSrid, maxCurveVertices);
            return true;
        }
        catch (ArgumentException)
        {
            error = "Invalid geometry.";
            return false;
        }
    }

    private static string NormalizeGeometryInput(string geometry, string? geometryType)
    {
        var trimmed = geometry.Trim();
        if (trimmed.StartsWith('{'))
        {
            return trimmed;
        }

        var parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 4 &&
            parts.All(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
        {
            return $"{{\"xmin\":{parts[0]},\"ymin\":{parts[1]},\"xmax\":{parts[2]},\"ymax\":{parts[3]}}}";
        }

        if (parts.Length == 2 &&
            parts.All(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
        {
            return $"{{\"x\":{parts[0]},\"y\":{parts[1]}}}";
        }

        return trimmed;
    }

    private static bool IsSupportedSpatialFilterGeometryType(string geometryType)
        => geometryType.Equals("esriGeometryEnvelope", StringComparison.OrdinalIgnoreCase) ||
           geometryType.Equals("esriGeometryPolygon", StringComparison.OrdinalIgnoreCase) ||
           geometryType.Equals("esriGeometryPoint", StringComparison.OrdinalIgnoreCase) ||
           geometryType.Equals("esriGeometryMultipoint", StringComparison.OrdinalIgnoreCase) ||
           geometryType.Equals("esriGeometryPolyline", StringComparison.OrdinalIgnoreCase);

    private static bool IsSupportedSpatialRelationship(string? spatialRel, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(spatialRel))
        {
            return true;
        }

        switch (spatialRel.ToLowerInvariant())
        {
            case "esrispatialrelintersects":
            case "esrispatialrelenvelopeintersects":
            case "esrispatialrelcontains":
            case "esrispatialrelwithin":
            case "esrispatialreloverlaps":
                return true;
            default:
                error = $"Unsupported spatialRel '{spatialRel}'. Supported: esriSpatialRelIntersects, esriSpatialRelEnvelopeIntersects, esriSpatialRelContains, esriSpatialRelWithin, esriSpatialRelOverlaps.";
                return false;
        }
    }

    private static bool TryParseOrderByFields(
        string? raw,
        out IReadOnlyList<ImageServerCatalogOrderBy> orderBy,
        out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            orderBy = [];
            return true;
        }

        if (RequestedSort.ExceedsMaxTerms(raw))
        {
            error = RequestedSort.TooManyTermsMessage("orderByFields");
            orderBy = [];
            return false;
        }

        var terms = new List<ImageServerCatalogOrderBy>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var tokens = part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var fieldName = tokens.Length > 0 ? tokens[0] : string.Empty;
            var canonical = ImageServerCatalogFields.ResolveCanonicalName(fieldName);
            if (canonical is null)
            {
                error = $"Unknown orderByFields field '{fieldName}'.";
                orderBy = [];
                return false;
            }

            var descending = false;
            if (tokens.Length > 1)
            {
                if (tokens[1].Equals("DESC", StringComparison.OrdinalIgnoreCase))
                {
                    descending = true;
                }
                else if (!tokens[1].Equals("ASC", StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Invalid sort direction '{tokens[1]}' in orderByFields. Use ASC or DESC.";
                    orderBy = [];
                    return false;
                }
            }

            terms.Add(new ImageServerCatalogOrderBy(canonical, descending));
        }

        orderBy = terms;
        return true;
    }

    private static bool TryParseOutFields(
        string? raw,
        out IReadOnlyList<string>? outFields,
        out string? error)
    {
        error = null;
        outFields = null;
        if (string.IsNullOrWhiteSpace(raw) || raw.Trim() == "*")
        {
            return true;
        }

        var selected = new List<string> { "OBJECTID" };
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var canonical = ImageServerCatalogFields.ResolveCanonicalName(part);
            if (canonical is null)
            {
                error = $"Unknown outFields field '{part}'.";
                return false;
            }

            if (!selected.Contains(canonical, StringComparer.Ordinal))
            {
                selected.Add(canonical);
            }
        }

        outFields = selected;
        return true;
    }

    private static IResult BuildResponse(
        ImageServerCatalogPage page,
        ImageServerCatalogQuery query,
        ImmutableArray<string> maskedFields)
    {
        if (query.ReturnCountOnly)
        {
            var countResponse = new CatalogCountResponse { Count = page.TotalCount };
            return Results.Json(countResponse, ImageServerJsonContext.Default.CatalogCountResponse);
        }

        if (query.ReturnIdsOnly)
        {
            var idsResponse = new CatalogObjectIdsResponse
            {
                ObjectIdFieldName = "OBJECTID",
                ObjectIds = page.Items.Select(item => item.ObjectId).OrderBy(id => id).ToArray(),
            };
            return Results.Json(idsResponse, ImageServerJsonContext.Default.CatalogObjectIdsResponse);
        }

        if (query.ReturnExtentOnly)
        {
            var extentSrid = page.AggregateExtent?.Srid ?? page.NativeSrid ?? 4326;
            var spatialReference = new SpatialReference
            {
                Wkid = extentSrid,
                LatestWkid = extentSrid,
            };

            var extentResponse = new CatalogExtentResponse
            {
                Extent = new ImageServerExtent
                {
                    XMin = page.AggregateExtent?.XMin ?? 0,
                    YMin = page.AggregateExtent?.YMin ?? 0,
                    XMax = page.AggregateExtent?.XMax ?? 0,
                    YMax = page.AggregateExtent?.YMax ?? 0,
                    SpatialReference = spatialReference,
                },
            };
            return Results.Json(extentResponse, ImageServerJsonContext.Default.CatalogExtentResponse);
        }

        // The aggregate extent is already reprojected into outSR by the catalog reader
        // when a transform is available, so its SRID is authoritative for the response
        // envelope. Falling back to the native SRID keeps the envelope honest when no
        // reprojection occurred (transform unavailable or outSR omitted).
        var responseSrid = page.AggregateExtent?.Srid
            ?? page.NativeSrid
            ?? 4326;

        var response = new CatalogQueryResponse
        {
            ObjectIdFieldName = "OBJECTID",
            GlobalIdFieldName = string.Empty,
            GeometryType = "esriGeometryPolygon",
            SpatialReference = new SpatialReference
            {
                Wkid = responseSrid,
                LatestWkid = responseSrid,
            },
            Fields = BuildCatalogFields(query.OutFields, maskedFields),
            Features = page.Items.Select(item => BuildFeature(item, query, maskedFields)).ToArray(),
            ExceededTransferLimit = page.ExceededTransferLimit,
        };

        return Results.Json(response, ImageServerJsonContext.Default.CatalogQueryResponse);
    }

    private static CatalogQueryFeature BuildFeature(
        ImageServerCatalogItem item,
        ImageServerCatalogQuery query,
        ImmutableArray<string> maskedFields)
    {
        var attributes = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["OBJECTID"] = item.ObjectId,
            ["Name"] = item.Name,
            ["MinPS"] = item.MinPixelSize,
            ["MaxPS"] = item.MaxPixelSize,
            ["LowPS"] = item.LowPixelSize,
            ["HighPS"] = item.HighPixelSize,
            ["CenterX"] = item.CenterX,
            ["CenterY"] = item.CenterY,
            ["ZOrder"] = item.ZOrder,
            ["Shape_Length"] = item.ShapeLength,
            ["Shape_Area"] = item.ShapeArea,
            ["BandCount"] = item.BandCount,
            ["PixelType"] = item.PixelType,
            ["AcquisitionDate"] = item.AcquisitionDate?.ToUnixTimeMilliseconds(),
            ["CreatedAt"] = item.CreatedAt.ToUnixTimeMilliseconds(),
        };

        // Project to the requested outFields when supplied. OBJECTID is always
        // retained by TryParseOutFields so the projected set is never empty.
        if (query.OutFields is { Count: > 0 })
        {
            var allowed = new HashSet<string>(query.OutFields, StringComparer.OrdinalIgnoreCase);
            attributes = attributes
                .Where(pair => allowed.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        }

        // Fail-secure field masking: drop masked attributes AFTER the outFields
        // projection so a masked column is absent regardless of whether the caller
        // explicitly requested it (matching the FeatureServer jsonb-key masking
        // semantics).
        if (!maskedFields.IsDefaultOrEmpty)
        {
            foreach (var masked in maskedFields)
            {
                attributes.Remove(masked);
            }
        }

        CatalogQueryGeometry? geometry = null;
        if (query.ReturnGeometry && item.FootprintRings is { Length: > 0 })
        {
            // Stamp the geometry with the actual coordinate SRID. The catalog reader
            // reprojects footprint rings into outSR when a transform is available and
            // updates FootprintSrid accordingly, so this SR always matches the rings.
            var geometrySrid = item.FootprintSrid ?? 4326;
            geometry = new CatalogQueryGeometry
            {
                Rings = item.FootprintRings,
                SpatialReference = new SpatialReference
                {
                    Wkid = geometrySrid,
                    LatestWkid = geometrySrid,
                },
            };
        }

        return new CatalogQueryFeature
        {
            Attributes = attributes,
            Geometry = geometry,
        };
    }

    internal static Field[] BuildCatalogFields(
        IReadOnlyList<string>? outFields = null,
        ImmutableArray<string> maskedFields = default)
    {
        // Drop masked fields from the advertised schema so the response field set
        // matches the masked attribute set.
        var fields = ImageServerCatalogFields.Schema(maskedFields);
        if (outFields is not { Count: > 0 })
        {
            return fields;
        }

        // Preserve the canonical field order rather than the caller's order so the
        // schema stays stable and matches the attribute emit order.
        var allowed = new HashSet<string>(outFields, StringComparer.OrdinalIgnoreCase);
        return fields.Where(field => allowed.Contains(field.Name)).ToArray();
    }

    private static (List<long>? Ids, string? Error) ParseObjectIds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, null);
        }

        var trimmed = raw.Trim();
        return trimmed.StartsWith('[')
            ? ParseObjectIdsJsonArray(trimmed)
            : ParseObjectIdsCsv(trimmed);
    }

    private static (List<long>? Ids, string? Error) ParseObjectIdsJsonArray(string trimmed)
    {
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return (null, "objectIds must be a JSON array or comma-separated list of integer ids.");
            }

            if (doc.RootElement.GetArrayLength() > ImageServerRequestLimits.MaxRasterIds)
            {
                return (null, $"objectIds may list at most {ImageServerRequestLimits.MaxRasterIds} catalog object IDs.");
            }

            var ids = new List<long>(doc.RootElement.GetArrayLength());
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (TryReadObjectIdElement(element) is not { } id)
                {
                    return (null, "objectIds must contain valid integer ids.");
                }

                ids.Add(id);
            }

            return ids.Count == 0
                ? (null, "objectIds must contain at least one valid integer id.")
                : (ids, null);
        }
        catch (JsonException)
        {
            return (null, "objectIds must be a valid JSON array or comma-separated list of integer ids.");
        }
    }

    private static long? TryReadObjectIdElement(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var id))
        {
            return id;
        }

        if (element.ValueKind == JsonValueKind.String &&
            long.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var stringId))
        {
            return stringId;
        }

        return null;
    }

    private static (List<long>? Ids, string? Error) ParseObjectIdsCsv(string trimmed)
    {
        if (ImageServerRequestLimits.ExceedsListLimit(trimmed, ImageServerRequestLimits.MaxRasterIds))
        {
            return (null, $"objectIds may list at most {ImageServerRequestLimits.MaxRasterIds} catalog object IDs.");
        }

        var parts = trimmed.Split(',', StringSplitOptions.TrimEntries);
        var parsed = new List<long>(parts.Length);
        foreach (var part in parts)
        {
            if (!long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                return (null, $"Invalid objectId '{part}'.");
            }

            parsed.Add(id);
        }

        return parsed.Count == 0
            ? (null, "objectIds must contain at least one valid integer id.")
            : (parsed, null);
    }

    private static bool IsSupportedFormat(string? format)
        => string.IsNullOrWhiteSpace(format) ||
           string.Equals(format, "json", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(format, "pjson", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseInt(string? value, out int parsed, int defaultValue)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            parsed = defaultValue;
            return true;
        }

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed);
    }

    private static bool ParseBool(string? value, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        return value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("1", StringComparison.OrdinalIgnoreCase);
    }
}
