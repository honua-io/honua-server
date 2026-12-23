// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Infrastructure.Models;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal sealed class ImageServerSamplesHandler
{
    private const int DefaultMaxSampleCount = 1000;

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IRasterStore _rasterStore;
    private readonly IZarrPointSliceReader _zarrPointSliceReader;
    private readonly ILogger<ImageServerSamplesHandler> _logger;

    public ImageServerSamplesHandler(
        IMetadataV2GraphProvider graphProvider,
        IRasterStore rasterStore,
        IZarrPointSliceReader zarrPointSliceReader,
        ILogger<ImageServerSamplesHandler> logger)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _rasterStore = rasterStore ?? throw new ArgumentNullException(nameof(rasterStore));
        _zarrPointSliceReader = zarrPointSliceReader ?? throw new ArgumentNullException(nameof(zarrPointSliceReader));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IResult> GetSamplesAsync(
        HttpContext context,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        CancellationToken cancellationToken)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "get-samples",
            HonuaTelemetry.Protocols.ImageServer,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "get-samples");

        try
        {
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context) is not { } resolved)
            {
                ImageServerLog.LayerNotFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
            }

            if (!IsSupportedFormat(ImageServerRequestValues.GetString(values, "f")))
            {
                ImageServerLog.InvalidIdentifyParameters(_logger, layerId, "Unsupported format");
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    "Only JSON format is supported. Use f=json or f=pjson.");
            }

            var maxSampleCount = ResolveSampleCount(ImageServerRequestValues.GetString(values, "sampleCount"));
            var sampleDistanceRaw = ImageServerRequestValues.GetString(values, "sampleDistance");
            double? sampleDistance = null;
            if (!string.IsNullOrWhiteSpace(sampleDistanceRaw))
            {
                if (!double.TryParse(sampleDistanceRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDistance) ||
                    !double.IsFinite(parsedDistance) || parsedDistance <= 0)
                {
                    return StandardErrorHelpers.CreateBadRequest(context, "sampleDistance must be a positive finite number.");
                }

                sampleDistance = parsedDistance;
            }

            var interpolation = ImageServerRequestValues.GetString(values, "interpolation");
            if (!string.IsNullOrWhiteSpace(interpolation) &&
                !string.Equals(interpolation, "RSP_NearestNeighbor", StringComparison.OrdinalIgnoreCase))
            {
                return StandardErrorHelpers.CreateNotImplemented(
                    context,
                    "getSamples supports RSP_NearestNeighbor interpolation only.");
            }

            if (!ImageServerGeometryHelpers.TryGetSamplePoints(
                    ImageServerRequestValues.GetString(values, "geometry"), sampleDistance, maxSampleCount, out var samplePoints, out var geometryError))
            {
                ImageServerLog.InvalidIdentifyParameters(_logger, layerId, geometryError ?? "Invalid geometry");
                return StandardErrorHelpers.CreateBadRequest(context, geometryError ?? "Invalid geometry.");
            }

            if (!ImageServerMosaicHelpers.TryParseTime(ImageServerRequestValues.GetString(values, "time"), out var timestamp, out var timeStart, out var timeError))
            {
                ImageServerLog.InvalidIdentifyParameters(_logger, layerId, timeError ?? "Invalid time");
                return StandardErrorHelpers.CreateBadRequest(context, timeError ?? "Invalid time.");
            }

            // multidimensionalDefinition selects a per-slice (time/StdZ/elevation coordinate) view
            // of a registered multidimensional cube. The requested dimension coordinate is resolved
            // to a Zarr slice index and the pinned cell is read through the shared Zarr subset
            // pipeline. Layers without a servable Zarr store stay metadata-only and return
            // an honest 501 rather than silently sampling the dimension-collapsed raster.
            if (!ImageServerMultidimensionalDefinition.TryParse(
                    ImageServerRequestValues.GetString(values, "multidimensionalDefinition"), out var dimensionConstraints, out var multidimError))
            {
                ImageServerLog.InvalidIdentifyParameters(_logger, layerId, multidimError ?? "Invalid multidimensionalDefinition");
                return StandardErrorHelpers.CreateBadRequest(context, multidimError ?? "Invalid multidimensionalDefinition.");
            }

            if (dimensionConstraints.Count > 0)
            {
                return await GetMultidimensionalSamplesAsync(
                        context, layerId, samplePoints, dimensionConstraints, ImageServerRequestValues.GetString(values, "sr"), cancellationToken)
                    .ConfigureAwait(false);
            }

            var editionError = ImageServerMosaicHelpers.RequireTemporalMosaicAccess(context, timestamp, timeStart);
            if (editionError != null)
            {
                return editionError;
            }

            // Same mosaicRule contract as exportImage and identify: lock to the requested
            // rasters, honour ordering, and reject an unsupported where or method.
            if (!ImageServerMosaicRule.TryParse(ImageServerRequestValues.GetString(values, "mosaicRule"), out var mosaicRule, out var mosaicRuleError, out var mosaicRuleNotImplemented))
            {
                ImageServerLog.InvalidIdentifyParameters(_logger, layerId, mosaicRuleError);
                return mosaicRuleNotImplemented
                    ? StandardErrorHelpers.CreateNotImplemented(context, mosaicRuleError)
                    : StandardErrorHelpers.CreateBadRequest(context, mosaicRuleError);
            }

            if (await ImageServerCatalogSecurity.ValidateMosaicAndTimeAsync(
                    context,
                    resolved.Resource,
                    (timestamp, timeStart, mosaicRule),
                    "getSamples references a masked catalog field.",
                    cancellationToken).ConfigureAwait(false) is { } maskError)
            {
                return maskError;
            }

            var maskedFields = await ImageServerCatalogSecurity.TryResolveMasksAsync(context, resolved.Resource, cancellationToken)
                .ConfigureAwait(false);
            var rasterIdMasked = ImageServerCatalogSecurity.IsMasked(maskedFields, "OBJECTID");
            var requestSrid = ImageServerGeometryHelpers.TryParseSrid(ImageServerRequestValues.GetString(values, "sr"));
            var mergeStrategy = mosaicRule.Operation
                ?? ImageServerV2Lookups.ResolveMergeStrategy(resolved.Resource, mosaicRule: null);
            var isLockRaster = mosaicRule.Method == MosaicMethod.LockRaster;

            var cogSampler = new ImageServerCogSampler(context, new(snapshot, resolved.Publication, []))
            {
                LockRasterIds = mosaicRule.RestrictedRasterIds,
            };
            var count = Math.Min(samplePoints.Count, maxSampleCount);
            var samples = new List<SampleEntry>(count);
            RasterPointSamples? batch = null;
            if (count > 1 && timestamp is null && timeStart is null && !isLockRaster &&
                _rasterStore is ISingleRasterPointSampler sampler)
            {
                var coordinates = GetSampleCoordinates(samplePoints, count, requestSrid);
                batch = await sampler.TrySampleSingleRasterAsync(layerId, coordinates, cancellationToken).ConfigureAwait(false);
            }

            for (var i = 0; i < count; i++)
            {
                var point = samplePoints[i];
                var srid = point.Srid ?? requestSrid;
                if (batch?.BandValues[i] is { } bands)
                {
                    samples.Add(CreateSampleEntry(point with { Srid = srid }, bands, (rasterIdMasked ? null : batch.RasterId, batch.Resolution)));
                    continue;
                }

                var selectedRasters = batch is null
                    ? mosaicRule.RestrictToLockedRasters(await _rasterStore.QueryRastersAsync(layerId, new RasterSelectionQuery
                    {
                        Geometry = ImageServerMosaicHelpers.CreatePointGeometry(point.X, point.Y),
                        GeometrySrid = srid,
                        Timestamp = isLockRaster ? null : timestamp,
                        TimeStart = isLockRaster ? null : timeStart,
                    }, cancellationToken))
                    : [];
                var cog = selectedRasters.Length == 0 ? await cogSampler.ReadAsync(new(point.X, point.Y, srid), cancellationToken).ConfigureAwait(false) : null;
                if (cog?.Refusal is { } cogRefusal)
                {
                    return cogRefusal;
                }

                selectedRasters = cog?.Raster is { } cogRaster ? [cogRaster] : selectedRasters;
                if (selectedRasters.Length == 0)
                {
                    continue;
                }

                if (mosaicRule.Method == MosaicMethod.Unsupported && selectedRasters.Length > 1)
                {
                    const string unsupportedMessage = "mosaicRule mosaicMethod is not implemented on this service.";
                    ImageServerLog.InvalidIdentifyParameters(_logger, layerId, unsupportedMessage);
                    return StandardErrorHelpers.CreateNotImplemented(context, unsupportedMessage);
                }

                var pixelResult = cog?.Pixel ?? (selectedRasters.Length == 1
                    ? await _rasterStore.IdentifyAsync(layerId, selectedRasters[0].Id, point.X, point.Y, srid, cancellationToken: cancellationToken)
                    : await _rasterStore.IdentifyMosaicAsync(
                        layerId,
                        selectedRasters.Select(static raster => raster.Id).ToArray(),
                        mergeStrategy,
                        point.X,
                        point.Y,
                        srid,
                        rendering: null,
                        ordering: mosaicRule.ToOrdering(),
                        attributeSort: mosaicRule.ToAttributeSort(),
                        cancellationToken: cancellationToken));

                samples.Add(CreateSampleEntry(new(pixelResult.X, pixelResult.Y, srid), pixelResult.BandValues,
                    (selectedRasters.Length == 1 && !rasterIdMasked ? selectedRasters[0].Id : null, ResolveResolution(selectedRasters))));
            }

            ImageServerLog.IdentifyCompleted(_logger, layerId, samples.Count > 0, samples.Count);
            scope.SetSuccess(samples.Count);

            var response = new GetSamplesResponse { Samples = samples.ToArray() };
            return Results.Json(response, ImageServerJsonContext.Default.GetSamplesResponse);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImageServerLog.IdentifyFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "An error occurred while sampling pixel values.");
        }
    }

    private async Task<IResult> GetMultidimensionalSamplesAsync(
        HttpContext context,
        int layerId,
        IReadOnlyList<ImageServerGeometryHelpers.SamplePoint> samplePoints,
        IReadOnlyList<ImageServerDimensionConstraint> constraints,
        string? srRaw,
        CancellationToken cancellationToken)
    {
        var requestSrid = ImageServerGeometryHelpers.TryParseSrid(srRaw);
        var maxSampleCount = DefaultMaxSampleCount;
        var samples = new List<SampleEntry>(Math.Min(samplePoints.Count, maxSampleCount));
        if (constraints.Any(static constraint => constraint.Values.Length != 1))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "getSamples point reads require exactly one coordinate value per multidimensionalDefinition entry.");
        }

        var selections = constraints.Select(static constraint => new ZarrPointSliceSelection(
            string.IsNullOrWhiteSpace(constraint.VariableName) ? null : constraint.VariableName,
            constraint.DimensionName,
            constraint.Values[0])).ToArray();

        var pointsToRead = samplePoints.Take(maxSampleCount).ToArray();
        var reads = await _zarrPointSliceReader
            .ReadBatchAsync(
                layerId,
                pointsToRead.Select(point => new ZarrPointSliceReadRequest(
                    point.X,
                    point.Y,
                    point.Srid ?? requestSrid,
                    selections)).ToArray(),
                cancellationToken)
            .ConfigureAwait(false);

        for (var i = 0; i < reads.Count; i++)
        {
            var point = pointsToRead[i];
            var read = reads[i];

            if (read.Status != ZarrPointSliceReadStatus.Success)
            {
                if (read.Status == ZarrPointSliceReadStatus.OutsideCoverage)
                {
                    continue;
                }

                var message = read.Error ?? "multidimensionalDefinition could not be resolved.";
                ImageServerLog.InvalidIdentifyParameters(_logger, layerId, message);
                if (read.Status is ZarrPointSliceReadStatus.RegistrationNotFound or ZarrPointSliceReadStatus.ReaderUnavailable)
                {
                    return StandardErrorHelpers.CreateNotImplemented(context, message);
                }

                return read.Status == ZarrPointSliceReadStatus.ReadFailed
                    ? StandardErrorHelpers.CreateInternalServerError(context, message)
                    : StandardErrorHelpers.CreateBadRequest(context, message);
            }

            var value = read.Value is { } sample && double.IsFinite(sample) ? (double?)sample : null;
            var srid = point.Srid ?? requestSrid;

            samples.Add(new SampleEntry
            {
                RasterId = null,
                Location = new SampleLocation
                {
                    X = point.X,
                    Y = point.Y,
                    SpatialReference = srid is null ? null : new SpatialReference { Wkid = srid.Value, LatestWkid = srid.Value },
                },
                Value = value is { } numeric ? FormatValue(numeric) : "NoData",
                Resolution = null,
                Attributes = new Dictionary<string, object?> { ["Value"] = value },
            });
        }

        ImageServerLog.IdentifyCompleted(_logger, layerId, samples.Count > 0, samples.Count);
        var response = new GetSamplesResponse { Samples = samples.ToArray() };
        return Results.Json(response, ImageServerJsonContext.Default.GetSamplesResponse);
    }

    private static int ResolveSampleCount(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) &&
            value > 0)
        {
            return Math.Min(value, DefaultMaxSampleCount);
        }

        return DefaultMaxSampleCount;
    }

    private static RasterSampleCoordinates GetSampleCoordinates(
        IReadOnlyList<ImageServerGeometryHelpers.SamplePoint> points, int count, int? requestSrid)
    {
        var x = new double[count];
        var y = new double[count];
        for (var i = 0; i < count; i++)
        {
            x[i] = points[i].X;
            y[i] = points[i].Y;
        }

        // All vertices of a GSR geometry share its spatial reference.
        return new RasterSampleCoordinates(points[0].Srid ?? requestSrid ?? 4326, x, y);
    }

    private static SampleEntry CreateSampleEntry(
        ImageServerGeometryHelpers.SamplePoint point, Dictionary<int, object?> bands, (long? Id, double? Resolution) raster)
        => new()
        {
            RasterId = raster.Id,
            Location = new SampleLocation
            {
                X = point.X,
                Y = point.Y,
                SpatialReference = point.Srid is { } wkid ? new SpatialReference { Wkid = wkid, LatestWkid = wkid } : null,
            },
            Value = FormatValue(bands),
            Resolution = raster.Resolution,
            Attributes = BuildAttributes(bands),
        };

    private static double? ResolveResolution(RasterInfo[] rasters)
    {
        var resolution = rasters
            .Select(r => r.GeoTransform is { Length: >= 2 } ? Math.Abs(r.GeoTransform[1]) : 0d)
            .Where(v => v > 0)
            .DefaultIfEmpty(0d)
            .Min();
        return resolution > 0 ? resolution : null;
    }

    private static string FormatValue(Dictionary<int, object?> bandValues)
    {
        if (bandValues.Count == 0)
        {
            return "NoData";
        }

        return string.Join(' ', bandValues
            .OrderBy(kvp => kvp.Key)
            .Select(kvp => kvp.Value?.ToString() ?? "NoData"));
    }

    private static string FormatValue(double value)
        => double.IsFinite(value) ? value.ToString(CultureInfo.InvariantCulture) : "NoData";

    private static Dictionary<string, object?> BuildAttributes(Dictionary<int, object?> bandValues)
    {
        var attributes = new Dictionary<string, object?>(bandValues.Count);
        foreach (var band in bandValues.OrderBy(kvp => kvp.Key))
        {
            attributes[$"Band_{band.Key}"] = band.Value;
        }

        return attributes;
    }

    private static bool IsSupportedFormat(string? format)
        => string.IsNullOrWhiteSpace(format) ||
           string.Equals(format, "json", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(format, "pjson", StringComparison.OrdinalIgnoreCase);
}
