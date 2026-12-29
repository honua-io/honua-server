// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal sealed class ImageServerIdentifyHandler
{
    private const int DefaultMaxGeometryInputLength = 5_242_880;
    private const int MaxGeometryInputLengthUpperBound = 10_000_000;
    private const string PointGeometryType = "esriGeometryPoint";
    private const string EnvelopeGeometryType = "esriGeometryEnvelope";
    private const string PolygonGeometryType = "esriGeometryPolygon";

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IRasterStore _rasterStore;
    private readonly IZarrPointSliceReader _zarrPointSliceReader;
    private readonly ILogger<ImageServerIdentifyHandler> _logger;

    public ImageServerIdentifyHandler(
        IMetadataV2GraphProvider graphProvider,
        IRasterStore rasterStore,
        IZarrPointSliceReader zarrPointSliceReader,
        ILogger<ImageServerIdentifyHandler> logger)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _rasterStore = rasterStore ?? throw new ArgumentNullException(nameof(rasterStore));
        _zarrPointSliceReader = zarrPointSliceReader ?? throw new ArgumentNullException(nameof(zarrPointSliceReader));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IResult> IdentifyAsync(
        HttpContext context,
        int layerId,
        IdentifyRequest request,
        CancellationToken cancellationToken = default)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "identify",
            HonuaTelemetry.Protocols.ImageServer,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "identify-pixel");

        try
        {
            // Validate layer exists in the Metadata v2 graph
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context) is not { } resolved)
            {
                ImageServerLog.LayerNotFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
            }

            if (!string.IsNullOrWhiteSpace(request.GeometryType) &&
                !IsSupportedGeometryType(request.GeometryType))
            {
                ImageServerLog.InvalidIdentifyParameters(_logger, layerId, "Unsupported geometry type");
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"Unsupported geometryType '{request.GeometryType}'. Supported: {PointGeometryType}, {EnvelopeGeometryType}, {PolygonGeometryType}.");
            }

            // Parse geometry coordinates. Point geometries identify at the point; envelope and
            // polygon geometries identify at their centroid (the representative pixel for the
            // AOI), matching how GSR resolves a single identify value for an area geometry.
            var (x, y, srid, geometryError) = ParseGeometry(request, ResolveMaxGeometryInputLength(context));
            if (!x.HasValue || !y.HasValue)
            {
                var message = geometryError ?? "Invalid geometry coordinates";
                ImageServerLog.InvalidIdentifyParameters(_logger, layerId, message);
                return StandardErrorHelpers.CreateBadRequest(context, message);
            }

            var maskedFields = await ImageServerCatalogSecurity.ResolveMasksAsync(
                context, resolved.Resource, cancellationToken).ConfigureAwait(false);

            if (!ImageServerMultidimensionalDefinition.TryParse(
                    request.MultidimensionalDefinition, out var dimensionConstraints, out var multidimensionalError))
            {
                ImageServerLog.InvalidIdentifyParameters(
                    _logger,
                    layerId,
                    multidimensionalError ?? "Invalid multidimensionalDefinition");
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    multidimensionalError ?? "Invalid multidimensionalDefinition.");
            }

            if (dimensionConstraints.Count > 0)
            {
                scope.WithTag("honua.slice.selection_count", dimensionConstraints.Count);
                return await IdentifyMultidimensionalSliceAsync(
                        context,
                        layerId,
                        request,
                        resolved.DisplayName,
                        maskedFields,
                        x.Value,
                        y.Value,
                        srid,
                        dimensionConstraints,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!ImageServerMosaicHelpers.TryParseTime(request.Time, out var timestamp, out var timeStart, out var timeError))
            {
                ImageServerLog.InvalidIdentifyParameters(_logger, layerId, timeError ?? "Invalid time parameter");
                return StandardErrorHelpers.CreateBadRequest(context, timeError ?? "Invalid time parameter.");
            }

            // CONTRACT CHANGE: when a renderingRule is supplied, identify returns the
            // RENDERED pixel value (post clip/stretch/colormap), matching GSR ImageServer's
            // identify-with-renderingRule behaviour, instead of the raw source value. When no
            // renderingRule is supplied the raw-value contract is preserved unchanged. The same
            // Stretch/Colormap/Clip the exportImage path executes are applied at the sampled
            // pixel via the shared raster pipeline; unsupported chains surface 400/501 as in export.
            RasterIdentifyRendering? rendering = null;
            if (!string.IsNullOrWhiteSpace(request.RenderingRule) &&
                !TryMapRenderingRule(request.RenderingRule, out rendering, out var renderingError, out var notImplemented))
            {
                ImageServerLog.InvalidIdentifyParameters(_logger, layerId, renderingError ?? "Invalid renderingRule");
                return notImplemented
                    ? StandardErrorHelpers.CreateNotImplemented(context, renderingError ?? "renderingRule is not implemented.")
                    : StandardErrorHelpers.CreateBadRequest(context, renderingError ?? "renderingRule is not supported.");
            }

            var editionError = ImageServerMosaicHelpers.RequireTemporalMosaicAccess(context, timestamp, timeStart);
            if (editionError != null)
            {
                return editionError;
            }

            // identify parses mosaicRule with the same parser as exportImage, so an
            // esriMosaicLockRaster rule pins the identified catalog items exactly as export does
            // and a malformed rule is rejected instead of silently falling back to the mosaic.
            if (!ImageServerMosaicRule.TryParse(request.MosaicRule, out var mosaicRule, out var mosaicRuleError, out var mosaicRuleNotImplemented))
            {
                ImageServerLog.InvalidIdentifyParameters(_logger, layerId, mosaicRuleError);
                return mosaicRuleNotImplemented
                    ? StandardErrorHelpers.CreateNotImplemented(context, mosaicRuleError)
                    : StandardErrorHelpers.CreateBadRequest(context, mosaicRuleError);
            }

            try
            {
                ImageServerCatalogSecurity.ValidateMosaicAndTime(timestamp, timeStart, mosaicRule, maskedFields);
            }
            catch (ImageServerCatalogFilterException)
            {
                return StandardErrorHelpers.CreateBadRequest(context, "Identify references a masked catalog field.");
            }

            var mergeStrategy = mosaicRule.Operation
                ?? ImageServerV2Lookups.ResolveMergeStrategy(resolved.Resource, mosaicRule: null);
            var isLockRaster = mosaicRule.Method == MosaicMethod.LockRaster;

            // A locked raster set is independent of the temporal newest-batch snapshot (as in
            // exportImage), so the time filter is dropped and the locked ids are intersected with
            // the rasters under the point.
            var selectionQuery = new RasterSelectionQuery
            {
                Geometry = ImageServerMosaicHelpers.CreatePointGeometry(x.Value, y.Value),
                GeometrySrid = srid,
                Timestamp = isLockRaster ? null : timestamp,
                TimeStart = isLockRaster ? null : timeStart
            };
            var selectedRasters = await _rasterStore.QueryRastersAsync(layerId, selectionQuery, cancellationToken);
            if (isLockRaster)
            {
                var lockedIds = new HashSet<long>(mosaicRule.LockRasterIds ?? []);
                selectedRasters = selectedRasters.Where(raster => lockedIds.Contains(raster.Id)).ToArray();
            }

            var cogPoint = new ImageServerCogIdentifyRequest(new(snapshot, resolved.Publication, []), x.Value, y.Value)
            {
                Srid = srid,
                HasRenderingRule = rendering is not null,
                LockRasterIds = mosaicRule.RestrictedRasterIds,
            };
            var cog = selectedRasters.Length == 0 ? await ImageServerCogIdentify.TryReadAsync(context, cogPoint, cancellationToken).ConfigureAwait(false) : null;
            if (cog?.Refusal is { } cogRefusal)
            {
                return cogRefusal;
            }

            selectedRasters = cog?.Raster is { } cogRaster ? [cogRaster] : selectedRasters;

            if (selectedRasters.Length == 0)
            {
                // GSR ImageServer identify returns a 200 NoData document (not a 404) when the
                // requested location does not intersect any raster, mirroring getSamples which
                // returns an empty 200. Returning 404 here breaks the GSR JS/Python SDK
                // imageService.identify call for out-of-extent or no-data points.
                ImageServerLog.NoRastersFound(_logger, layerId);
                var noDataResponse = new IdentifyResponse
                {
                    ObjectId = null,
                    Name = ImageServerCatalogSecurity.IsMasked(maskedFields, "Name") ? null : resolved.DisplayName,
                    Value = "NoData",
                    // No raster was sampled, and raster selection reads an sr-less geometry in each
                    // raster's own CRS, so the reference is only stated when the request supplied one.
                    Location = new Point
                    {
                        X = x.Value,
                        Y = y.Value,
                        SpatialReference = srid is null ? null : CreateLocationSpatialReference(srid)
                    },
                    Properties = WithoutNulls(new Dictionary<string, object?>
                    {
                        ["HasData"] = false,
                        ["Coordinates"] = $"{x.Value}, {y.Value}",
                        ["SRID"] = srid,
                        ["BandCount"] = 0
                    }),
                    CatalogItems = request.ReturnCatalogItems == true
                        ? new IdentifyCatalogItems { SpatialReference = srid is null ? null : CreateLocationSpatialReference(srid) }
                        : null
                };

                return Results.Json(noDataResponse, ImageServerJsonContext.Default.IdentifyResponse);
            }

            if (rendering?.Bands is { Length: > 0 } extractedBands &&
                selectedRasters.Any(raster => extractedBands.Any(band => band > raster.BandCount)))
            {
                const string bandRangeMessage = "ExtractBand selects a band outside the source band range.";
                ImageServerLog.InvalidIdentifyParameters(_logger, layerId, bandRangeMessage);
                return StandardErrorHelpers.CreateBadRequest(context, bandRangeMessage);
            }

            // A method this service cannot execute only changes a composited pixel, so it is rejected
            // (as in exportImage) when more than one raster would be merged.
            if (mosaicRule.Method == MosaicMethod.Unsupported && selectedRasters.Length > 1)
            {
                const string unsupportedMessage = "mosaicRule mosaicMethod is not implemented on this service.";
                ImageServerLog.InvalidIdentifyParameters(_logger, layerId, unsupportedMessage);
                return StandardErrorHelpers.CreateNotImplemented(context, unsupportedMessage);
            }

            ImageServerLog.IdentifyStarted(_logger, layerId, x.Value, y.Value);

            // Identify pixel values
            var pixelResult = cog?.Pixel ?? (selectedRasters.Length == 1
                ? await _rasterStore.IdentifyAsync(layerId, selectedRasters[0].Id, x.Value, y.Value, srid, rendering, cancellationToken)
                : await _rasterStore.IdentifyMosaicAsync(
                    layerId,
                    selectedRasters.Select(r => r.Id).ToArray(),
                    mergeStrategy,
                    x.Value,
                    y.Value,
                    srid,
                    rendering,
                    mosaicRule.ToOrdering(),
                    mosaicRule.ToAttributeSort(),
                    cancellationToken));

            // returnGeometry controls whether catalog item footprints are emitted. GSR
            // returns a polygon footprint on each participating catalog feature when
            // returnGeometry=true (the default) and omits it when false.
            var includeFootprint = request.ReturnGeometry != false;

            // A mosaic names the raster that supplied the pixel. Sort position is not that
            // raster: the store reports the id the same union kept, and a NoData neighbor stays
            // at visibility 0.
            var winner = WinningCatalogRaster(selectedRasters, pixelResult.ContributingRasterIds);
            var objectIdMasked = ImageServerCatalogSecurity.IsMasked(maskedFields, "OBJECTID");
            var nameMasked = ImageServerCatalogSecurity.IsMasked(maskedFields, "Name");
            var response = new IdentifyResponse
            {
                ObjectId = objectIdMasked
                    ? null
                    : winner?.Id ?? (selectedRasters.Length == 1 ? selectedRasters[0].Id : null),
                Name = nameMasked
                    ? null
                    : winner?.Name
                        ?? (selectedRasters.Length == 1
                            ? selectedRasters[0].Name
                            : $"{resolved.DisplayName} mosaic"),
                Value = FormatPixelValues(pixelResult.BandValues),
                Location = new Point
                {
                    X = pixelResult.X,
                    Y = pixelResult.Y,
                    SpatialReference = CreateLocationSpatialReference(pixelResult.Srid ?? srid)
                },
                Properties = CreateProperties(pixelResult, request.PixelSize),
                CatalogItems = request.ReturnCatalogItems == true
                    ? BuildCatalogItems(selectedRasters, includeFootprint, maskedFields)
                    : null,
                CatalogItemVisibilities = request.ReturnCatalogItems == true
                    ? CatalogVisibilities(selectedRasters, pixelResult.ContributingRasterIds)
                    : []
            };

            ImageServerLog.IdentifyCompleted(_logger, layerId, pixelResult.HasData, pixelResult.BandValues.Count);
            scope.SetSuccess(1);

            return Results.Json(response, ImageServerJsonContext.Default.IdentifyResponse);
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
            ImageServerLog.IdentifyFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "An error occurred while identifying pixel values.");
        }
    }

    private async Task<IResult> IdentifyMultidimensionalSliceAsync(
        HttpContext context,
        int layerId,
        IdentifyRequest request,
        string displayName,
        ImmutableArray<string> maskedFields,
        double x,
        double y,
        int? srid,
        IReadOnlyList<ImageServerDimensionConstraint> constraints,
        CancellationToken cancellationToken)
    {
        if (constraints.Any(static constraint => constraint.Values.Length != 1))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "identify point reads require exactly one coordinate value per multidimensionalDefinition entry.");
        }

        if (!string.IsNullOrWhiteSpace(request.Time) || !string.IsNullOrWhiteSpace(request.MosaicRule))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "time and mosaicRule cannot be combined with multidimensionalDefinition; select the time dimension in multidimensionalDefinition.");
        }

        if (!string.IsNullOrWhiteSpace(request.RenderingRule))
        {
            return StandardErrorHelpers.CreateNotImplemented(
                context,
                "renderingRule is not supported for multidimensional identify reads.");
        }

        var selections = constraints.Select(static constraint => new ZarrPointSliceSelection(
            string.IsNullOrWhiteSpace(constraint.VariableName) ? null : constraint.VariableName,
            constraint.DimensionName,
            constraint.Values[0])).ToArray();
        var read = await _zarrPointSliceReader
            .ReadAsync(layerId, x, y, srid, selections, cancellationToken)
            .ConfigureAwait(false);

        if (read.Status is ZarrPointSliceReadStatus.RegistrationNotFound or ZarrPointSliceReadStatus.ReaderUnavailable)
        {
            return StandardErrorHelpers.CreateNotImplemented(
                context,
                read.Error ?? "No readable multidimensional coverage is available for this layer.");
        }

        if (read.Status == ZarrPointSliceReadStatus.ReadFailed)
        {
            return StandardErrorHelpers.CreateInternalServerError(
                context,
                read.Error ?? "The multidimensional slice could not be read.");
        }

        if (read.Status == ZarrPointSliceReadStatus.InvalidSelection)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                read.Error ?? "multidimensionalDefinition could not be resolved.");
        }

        var hasData = read.Status == ZarrPointSliceReadStatus.Success &&
            read.Value is { } sample && double.IsFinite(sample);
        var value = hasData ? read.Value.GetValueOrDefault() : double.NaN;
        var response = new IdentifyResponse
        {
            ObjectId = null,
            Name = ImageServerCatalogSecurity.IsMasked(maskedFields, "Name") ? null : read.Variable ?? displayName,
            Value = hasData ? value.ToString(CultureInfo.InvariantCulture) : "NoData",
            // The slice reader samples an sr-less point in the coverage's native CRS, so the
            // location reference is only stated when the request supplied one.
            Location = new Point { X = x, Y = y, SpatialReference = srid is null ? null : CreateLocationSpatialReference(srid) },
            Properties = WithoutNulls(new Dictionary<string, object?>
            {
                ["HasData"] = hasData,
                ["Value"] = hasData ? value : null,
                ["Variable"] = read.Variable,
                ["SRID"] = srid,
                ["DimensionCount"] = constraints.Count,
            }),
            CatalogItems = request.ReturnCatalogItems == true
                ? new IdentifyCatalogItems { SpatialReference = srid is null ? null : CreateLocationSpatialReference(srid) }
                : null,
        };

        ImageServerLog.IdentifyCompleted(_logger, layerId, hasData, hasData ? 1 : 0);
        return Results.Json(response, ImageServerJsonContext.Default.IdentifyResponse);
    }

    // Translates a GSR renderingRule into the canonical RasterIdentifyRendering threaded
    // onto the identify call. Reuses the shared raster-function planner so identify honours the
    // exact same Stretch/Colormap/Clip support matrix (and 400/501 error semantics) as
    // exportImage and computeClass.
    private static bool TryMapRenderingRule(
        string renderingRuleJson,
        out RasterIdentifyRendering? rendering,
        out string? error,
        out bool notImplemented)
    {
        rendering = null;
        error = null;
        notImplemented = false;

        RasterFunctionDocument document;
        try
        {
            document = JsonSerializer.Deserialize(renderingRuleJson, ImageServerJsonContext.Default.RasterFunctionDocument)
                ?? throw new JsonException("Empty renderingRule document.");
        }
        catch (JsonException)
        {
            error = "renderingRule must be a valid raster function document.";
            return false;
        }

        var mapping = ImageServerRasterFunctionPlanner.MapRenderingRule(document);
        if (!mapping.Supported)
        {
            error = mapping.Reason ?? "renderingRule is not supported on this service.";
            notImplemented = mapping.IsNotImplemented;
            return false;
        }

        error = UnsupportedIdentifyCombination(mapping);
        rendering = error is null ? ToIdentifyRendering(mapping) : null;
        return error is null;
    }

    // BandArithmetic addresses source bands by index, so a band selection would make its
    // inputs ambiguous; exportImage refuses the same combination.
    private static string? UnsupportedIdentifyCombination(RenderingRuleMapping mapping)
        => mapping.BandArithmetic is not null && mapping.Bands is { Length: > 0 }
            ? "BandArithmetic cannot be combined with an ExtractBand selection."
            : null;

    // An Identity-only / StretchType=0 chain is an executable no-op: preserve the raw-value
    // contract by leaving rendering null so the store samples the source pixel.
    private static RasterIdentifyRendering? ToIdentifyRendering(RenderingRuleMapping mapping)
    {
        var resolved = new RasterIdentifyRendering(
            mapping.Stretch, mapping.Colormap, mapping.ClipRegion, mapping.BandArithmetic, mapping.Terrain)
        {
            Bands = mapping.Bands
        };
        return resolved.HasRendering ? resolved : null;
    }

    private static bool IsSupportedGeometryType(string geometryType)
        => geometryType.Equals(PointGeometryType, StringComparison.OrdinalIgnoreCase) ||
           geometryType.Equals(EnvelopeGeometryType, StringComparison.OrdinalIgnoreCase) ||
           geometryType.Equals(PolygonGeometryType, StringComparison.OrdinalIgnoreCase);

    private static int ResolveMaxGeometryInputLength(HttpContext context)
    {
        var configured = context.RequestServices.GetService<IOptions<LimitsOptions>>()?.Value.Geometry.MaxGeometrySize;
        return configured is > 0
            ? (int)Math.Clamp(configured.Value, 1, MaxGeometryInputLengthUpperBound)
            : DefaultMaxGeometryInputLength;
    }

    private static (double? x, double? y, int? srid, string? error) ParseGeometry(
        IdentifyRequest request,
        int maxGeometryInputLength)
    {
        if (string.IsNullOrWhiteSpace(request.Geometry))
        {
            return (null, null, null, null);
        }

        if (request.Geometry.Length > maxGeometryInputLength)
        {
            return (null, null, null, $"Geometry exceeds the maximum allowed length of {maxGeometryInputLength.ToString(CultureInfo.InvariantCulture)} characters.");
        }

        var srid = SpatialReferenceHelpers.TryParseSrid(request.Sr);
        if (!string.IsNullOrWhiteSpace(request.Sr) && !srid.HasValue)
        {
            return (null, null, null, null);
        }

        // Handle point geometry string (e.g., "x,y")
        if (!request.Geometry.TrimStart().StartsWith('{') && request.Geometry.Contains(','))
        {
            var coords = request.Geometry.Split(',', StringSplitOptions.TrimEntries);
            if (coords.Length == 2 &&
                double.TryParse(coords[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
                double.TryParse(coords[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) &&
                double.IsFinite(x) &&
                double.IsFinite(y))
            {
                return (x, y, srid, null);
            }
        }

        // The native GeoServices REST raster provider sends a two-key point literal.
        // Reuse MapServer's finite-coordinate parser without relaxing general JSON.
        if ((string.IsNullOrWhiteSpace(request.GeometryType) ||
             request.GeometryType.Equals(PointGeometryType, StringComparison.OrdinalIgnoreCase)) &&
            GeoServicesPointGeometryParser.TryParsePointLiteral(request.Geometry, out var literalX, out var literalY))
        {
            return (literalX, literalY, srid, null);
        }

        // Handle JSON geometry: point ({x,y}), envelope, or polygon (rings). For area
        // geometries the centroid of the bounding envelope is the representative identify
        // location. ImageServerGeometryHelpers centralises the GSR JSON envelope math so the
        // geometry parsing stays consistent with the compute/getSamples operations.
        if (request.Geometry.TrimStart().StartsWith('{'))
        {
            if (!ImageServerGeometryHelpers.TryGetEnvelope(request.Geometry, out var envelope, out _))
            {
                return (null, null, null, null);
            }

            var centerX = (envelope.XMin * 0.5) + (envelope.XMax * 0.5);
            var centerY = (envelope.YMin * 0.5) + (envelope.YMax * 0.5);
            if (!double.IsFinite(centerX) || !double.IsFinite(centerY))
            {
                return (null, null, null, null);
            }

            // Explicit sr wins; otherwise honour the geometry's embedded spatialReference.
            return (centerX, centerY, srid ?? envelope.Srid, null);
        }

        return (null, null, null, null);
    }

    // GSR identify reports the pixel as the band values in band order joined by ", "
    // ("17, 22, 39, 45"), or "NoData" when no band holds a value. Values are formatted
    // with the invariant culture so a client splitting on "," always recovers one value per band.
    private static string FormatPixelValues(Dictionary<int, object?> bandValues)
    {
        if (bandValues.Values.All(static value => value is null))
            return "NoData";

        return string.Join(", ", bandValues.OrderBy(kvp => kvp.Key).Select(kvp => FormatBandValue(kvp.Value)));
    }

    private static string FormatBandValue(object? value) => value switch
    {
        null => "NoData",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "NoData"
    };

    // The raster store interprets identify coordinates without an sr as WGS84, so the location
    // is labelled with the reference its coordinates are actually in.
    private static SpatialReference CreateLocationSpatialReference(int? srid)
    {
        var wkid = srid ?? 4326;
        return new SpatialReference { Wkid = wkid, LatestWkid = wkid };
    }

    private static Dictionary<string, object?> CreateProperties(
        Core.Features.Raster.Domain.PixelValueResult pixelResult,
        double? pixelSize)
    {
        var properties = new Dictionary<string, object?>
        {
            ["HasData"] = pixelResult.HasData,
            ["Coordinates"] = $"{pixelResult.X}, {pixelResult.Y}",
            ["SRID"] = pixelResult.Srid,
            ["BandCount"] = pixelResult.BandValues.Count
        };

        // pixelSize is the requested sampling resolution. The shared raster identify
        // path samples at the source/mosaic native resolution today, so the requested
        // value is echoed back for transparency rather than silently dropped; resolution-
        // specific pyramid selection is deferred follow-up scope.
        if (pixelSize.HasValue)
        {
            properties["PixelSize"] = pixelSize.Value;
        }

        // Add individual band values
        foreach (var band in pixelResult.BandValues.OrderBy(kvp => kvp.Key))
        {
            properties[$"Band_{band.Key}"] = SanitizeBandValue(band.Value);
        }

        return WithoutNulls(properties);
    }

    private static object? SanitizeBandValue(object? value) => value switch
    {
        double d when !double.IsFinite(d) => null,
        float f when !float.IsFinite(f) => null,
        _ => value,
    };

    // GSR identify "properties" is a flat name/value bag; native readers reject a JSON null
    // where they expect a value, so a member without a value is omitted rather than written null
    // (e.g. a NoData band, or an SRID the request did not state).
    private static Dictionary<string, object?> WithoutNulls(Dictionary<string, object?> properties)
    {
        foreach (var key in properties.Where(static pair => pair.Value is null).Select(static pair => pair.Key).ToArray())
        {
            properties.Remove(key);
        }

        return properties;
    }

    private static RasterInfo? WinningCatalogRaster(RasterInfo[] rasters, IReadOnlyList<long>? contributing)
    {
        if (contributing is not { Count: 1 })
        {
            return null;
        }

        var winnerId = contributing[0];
        foreach (var raster in rasters)
        {
            if (raster.Id == winnerId)
            {
                return raster;
            }
        }

        return null;
    }

    private static double[] CatalogVisibilities(RasterInfo[] rasters, IReadOnlyList<long>? contributing)
    {
        if (contributing is null)
        {
            return rasters.Select(static _ => 1.0).ToArray();
        }

        if (contributing.Count == 0)
        {
            return new double[rasters.Length];
        }

        var share = 1.0 / contributing.Count;
        var contributors = new HashSet<long>(contributing);
        var visibilities = new double[rasters.Length];
        for (var i = 0; i < rasters.Length; i++)
        {
            if (contributors.Contains(rasters[i].Id))
            {
                visibilities[i] = share;
            }
        }

        return visibilities;
    }

    private static IdentifyCatalogItems BuildCatalogItems(RasterInfo[] rasters, bool returnGeometry, ImmutableArray<string> maskedFields)
    {
        // Footprints are in each raster's own CRS, independently of the identify point.
        // Only advertise a shared reference when all catalog features agree.
        var srids = rasters.Select(raster => raster.Extent?.Srid ?? raster.Srid).Distinct().ToArray();
        return new IdentifyCatalogItems
        {
            SpatialReference = srids.Length == 1 ? CreateLocationSpatialReference(srids[0]) : null,
            Features = rasters.Select(raster => new CatalogQueryFeature
            {
                Attributes = new Dictionary<string, object?>
                {
                    ["OBJECTID"] = raster.Id,
                    ["Name"] = raster.Name
                }.Where(attribute => !ImageServerCatalogSecurity.IsMasked(maskedFields, attribute.Key))
                    .ToDictionary(attribute => attribute.Key, attribute => attribute.Value, StringComparer.OrdinalIgnoreCase),
                Geometry = returnGeometry ? BuildFootprint(raster) : null
            }).ToArray()
        };
    }

    private static CatalogQueryGeometry? BuildFootprint(RasterInfo raster)
    {
        if (raster.Extent is not { } extent)
        {
            return null;
        }

        return new CatalogQueryGeometry
        {
            Rings =
            [
                [
                    [extent.XMin, extent.YMin],
                    [extent.XMin, extent.YMax],
                    [extent.XMax, extent.YMax],
                    [extent.XMax, extent.YMin],
                    [extent.XMin, extent.YMin]
                ]
            ],
            SpatialReference = CreateLocationSpatialReference(extent.Srid ?? raster.Srid)
        };
    }
}
