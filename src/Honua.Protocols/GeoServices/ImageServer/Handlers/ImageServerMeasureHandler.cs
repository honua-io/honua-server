// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using IGeographicSridClassifier = Honua.Core.Features.Shared.Models.IGeographicSridClassifier;
using MeasureSpace = Honua.Protocols.GeoServices.ImageServer.Services.ImageServerMensurationMath.MeasureSpace;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal sealed class ImageServerMeasureHandler
{
    private readonly record struct MeasurePoint(double X, double Y, double? Z, int? Srid);

    private readonly record struct MeasureGeometry(
        MeasurePoint[] Points,
        string GeometryType,
        int? Srid,
        IReadOnlyList<MeasurePoint[]>? Rings = null);

    private readonly IRasterStore _rasterStore;
    private readonly ILogger<ImageServerMeasureHandler> _logger;
    private readonly IElevationService? _elevationService;
    private readonly ICoordinateTransformService? _transformService;
    private readonly IGeographicSridClassifier? _geographicSridClassifier;

    public ImageServerMeasureHandler(
        IRasterStore rasterStore,
        ILogger<ImageServerMeasureHandler> logger,
        IElevationService? elevationService = null,
        ICoordinateTransformService? transformService = null,
        IGeographicSridClassifier? geographicSridClassifier = null)
    {
        _rasterStore = rasterStore ?? throw new ArgumentNullException(nameof(rasterStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _elevationService = elevationService;
        _transformService = transformService;
        _geographicSridClassifier = geographicSridClassifier;
    }

    private async ValueTask<bool> ResolveSridIsGeographicAsync(int srid, CancellationToken cancellationToken)
    {
        if (_geographicSridClassifier is not null)
        {
            return await _geographicSridClassifier
                .IsGeographicForMeasurementAsync(srid, cancellationToken)
                .ConfigureAwait(false);
        }

        return ImageServerMensurationMath.IsGeographicSrid(srid);
    }

    public async Task<IResult> MeasureAsync(
        HttpContext context,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        CancellationToken cancellationToken)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "measure",
            HonuaTelemetry.Protocols.ImageServer,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "measure")
            .WithTag(HonuaTelemetry.Tags.LayerId, layerId.ToString(CultureInfo.InvariantCulture));

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var primary = await _rasterStore.GetPrimaryRasterInfoAsync(layerId, cancellationToken).ConfigureAwait(false);
            if (primary is not { } raster || raster.Id <= 0)
            {
                ImageServerLog.LayerNotFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
            }

            var maskedFields = await ImageServerCatalogSecurity.ResolveMasksAsync(
                context, layerId, cancellationToken).ConfigureAwait(false);
            var rasterName = ImageServerCatalogSecurity.IsMasked(maskedFields, "Name") ? null : raster.Name;

            if (!TryParseRequest(values, raster.Srid, out var operation, out var fromGeometry, out var toGeometry, out var error))
            {
                ImageServerLog.InvalidMeasureParameters(_logger, layerId, error ?? "Invalid measure parameter.");
                return StandardErrorHelpers.CreateBadRequest(context, error ?? "Invalid measure parameter.");
            }

            var normalizedOperation = operation.ToLowerInvariant();

            // DEM-backed height mensuration: heightFromBaseAndTop differences the ground
            // elevation at the base point and the top point against the raster's associated DEM
            // (raster_sensor_metadata.dem_source). Shadow-based height and pure-3D operations still
            // require sensor exterior orientation / shadow geometry that is not modeled, so they
            // keep the honest 501. Height ops with no DEM metadata also return 501.
            if (normalizedOperation == "esrimensurationheightfrombaseandtop" && toGeometry is not null)
            {
                return await MeasureDemHeightAsync(
                    context, layerId, raster, rasterName, fromGeometry.Points[0], toGeometry.Value.Points[0],
                    ImageServerRequestValues.GetString(values, "linearUnit") ?? "esriMeters", cancellationToken).ConfigureAwait(false);
            }

            // Shadow-based height mensuration (ADR-0065): the object height is derived from the
            // measured ground shadow length and the sun elevation modeled on the raster. Both the
            // base-and-top-shadow and top-and-top-shadow variants use height = shadowLength ·
            // tan(sunElevation); they return an honest 501 when no sun geometry is modeled.
            if (normalizedOperation is "esrimensurationheightfrombaseandtopshadow" or
                    "esrimensurationheightfromtopandtopshadow"
                && toGeometry is not null)
            {
                return await MeasureShadowHeightAsync(
                    context, layerId, raster, rasterName, fromGeometry.Points[0], toGeometry.Value.Points[0],
                    operation, ImageServerRequestValues.GetString(values, "linearUnit") ?? "esriMeters", cancellationToken).ConfigureAwait(false);
            }

            if (IsSensorDependentOperation(operation))
            {
                return StandardErrorHelpers.CreateNotImplemented(
                    context,
                    "Sensor-dependent ImageServer mensuration requires sensor/DEM metadata that is not modeled on this service.");
            }

            var linearUnit = ImageServerRequestValues.GetString(values, "linearUnit") ?? "esriMeters";
            var angularUnit = ImageServerRequestValues.GetString(values, "angularUnit") ?? "esriDUDecimalDegrees";
            var areaUnit = ImageServerRequestValues.GetString(values, "areaUnit") ?? "esriSquareMeters";

            var (response, operationError) = operation.ToLowerInvariant() switch
            {
                "esrimensurationpoint" => (BuildPointResponse(rasterName, fromGeometry.Points[0]), (string?)null),
                "esrimensurationdistanceandangle" => await BuildDistanceResponseAsync(
                    rasterName, fromGeometry.Points[0], toGeometry!.Value.Points[0], linearUnit, angularUnit, cancellationToken).ConfigureAwait(false),
                "esrimensurationareaandperimeter" => (await BuildAreaResponseAsync(
                    rasterName, fromGeometry, linearUnit, areaUnit, cancellationToken).ConfigureAwait(false), (string?)null),
                "esrimensurationcentroid" => (BuildPointResponse(
                    rasterName,
                    CalculateCentroid(
                        fromGeometry,
                        fromGeometry.Srid is int centroidSrid
                            && await ResolveSridIsGeographicAsync(centroidSrid, cancellationToken).ConfigureAwait(false))), (string?)null),
                _ => ((ImageServerMeasureResponse?)null, (string?)null)
            };

            if (operationError is not null)
            {
                return StandardErrorHelpers.CreateNotImplemented(context, operationError);
            }

            if (response is null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, $"Unsupported measureOperation '{operation}'.");
            }

            stopwatch.Stop();
            ImageServerLog.MeasureCompleted(_logger, layerId, operation, stopwatch.Elapsed.TotalMilliseconds);
            scope.SetSuccess(1);
            scope.CategorizeLatency(stopwatch.Elapsed.TotalMilliseconds);
            return Results.Json(response, ImageServerJsonContext.Default.ImageServerMeasureResponse);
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
            ImageServerLog.MeasureFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "ImageServer measure failed.");
        }
    }

    private static bool TryParseRequest(
        IReadOnlyDictionary<string, StringValues> values,
        int? serviceSrid,
        out string operation,
        out MeasureGeometry fromGeometry,
        out MeasureGeometry? toGeometry,
        out string? error)
    {
        operation = ImageServerRequestValues.GetString(values, "measureOperation") ?? string.Empty;
        fromGeometry = default;
        toGeometry = null;
        error = null;

        if (string.IsNullOrWhiteSpace(operation))
        {
            error = "measureOperation parameter is required.";
            return false;
        }

        var geometryType = ImageServerRequestValues.GetString(values, "geometryType") ?? "esriGeometryPoint";
        if (!TryParseGeometry(ImageServerRequestValues.GetString(values, "fromGeometry"), geometryType, serviceSrid, "fromGeometry", out fromGeometry, out error))
        {
            return false;
        }

        var normalizedOperation = operation.ToLowerInvariant();
        var requiresToGeometry = normalizedOperation is "esrimensurationdistanceandangle" or
            "esrimensurationdistanceandangle3d" or
            "esrimensurationheightfrombaseandtop" or
            "esrimensurationheightfrombaseandtopshadow" or
            "esrimensurationheightfromtopandtopshadow";
        if (requiresToGeometry)
        {
            if (!TryParseGeometry(ImageServerRequestValues.GetString(values, "toGeometry"), geometryType, serviceSrid, "toGeometry", out var parsedTo, out error))
            {
                return false;
            }

            toGeometry = parsedTo;
        }

        if ((normalizedOperation is "esrimensurationpoint" or "esrimensurationpoint3d" or
             "esrimensurationdistanceandangle" or "esrimensurationdistanceandangle3d") &&
            !string.Equals(fromGeometry.GeometryType, "esriGeometryPoint", StringComparison.OrdinalIgnoreCase))
        {
            error = "Point mensuration operations require geometryType=esriGeometryPoint.";
            return false;
        }

        if ((normalizedOperation is "esrimensurationareaandperimeter" or "esrimensurationareaandperimeter3d" or
             "esrimensurationcentroid" or "esrimensurationcentroid3d") &&
            string.Equals(fromGeometry.GeometryType, "esriGeometryPoint", StringComparison.OrdinalIgnoreCase))
        {
            error = "Area, perimeter, and centroid mensuration require polygon or envelope geometry.";
            return false;
        }

        return true;
    }

    private static bool TryParseGeometry(
        string? raw,
        string geometryType,
        int? serviceSrid,
        string parameterName,
        out MeasureGeometry geometry,
        out string? error)
    {
        geometry = default;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = $"{parameterName} parameter is required.";
            return false;
        }

        var normalizedType = NormalizeGeometryType(geometryType);
        if (normalizedType is null)
        {
            error = $"Unsupported geometryType '{geometryType}'.";
            return false;
        }

        var trimmed = raw.Trim();
        if (normalizedType == "esriGeometryPoint" && !trimmed.StartsWith('{'))
        {
            var parts = trimmed.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 2 ||
                !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
                !double.IsFinite(x) ||
                !double.IsFinite(y))
            {
                error = $"{parameterName} point syntax must be x,y.";
                return false;
            }

            geometry = new MeasureGeometry([new MeasurePoint(x, y, null, serviceSrid)], normalizedType, serviceSrid);
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = $"{parameterName} must be a JSON object.";
                return false;
            }

            var srid = ImageServerGeometryHelpers.ReadWkid(root) ?? serviceSrid;
            if (normalizedType == "esriGeometryPoint")
            {
                if (!TryGetJsonDouble(root, "x", out var x) ||
                    !TryGetJsonDouble(root, "y", out var y))
                {
                    error = $"{parameterName} must include x and y.";
                    return false;
                }

                double? z = null;
                if (root.TryGetProperty("z", out var zElement))
                {
                    if (zElement.ValueKind == JsonValueKind.Number)
                    {
                        if (!zElement.TryGetDouble(out var parsedZ) || !double.IsFinite(parsedZ))
                        {
                            error = $"{parameterName} z coordinate must be a finite number.";
                            return false;
                        }

                        z = parsedZ;
                    }
                }

                geometry = new MeasureGeometry([new MeasurePoint(x, y, z, srid)], normalizedType, srid);
                return true;
            }

            if (normalizedType == "esriGeometryEnvelope")
            {
                if (!TryGetJsonDouble(root, "xmin", out var xmin) ||
                    !TryGetJsonDouble(root, "ymin", out var ymin) ||
                    !TryGetJsonDouble(root, "xmax", out var xmax) ||
                    !TryGetJsonDouble(root, "ymax", out var ymax))
                {
                    error = $"{parameterName} envelope must include xmin, ymin, xmax, and ymax.";
                    return false;
                }

                MeasurePoint[] envelopeRing =
                [
                    new MeasurePoint(xmin, ymin, null, srid),
                    new MeasurePoint(xmin, ymax, null, srid),
                    new MeasurePoint(xmax, ymax, null, srid),
                    new MeasurePoint(xmax, ymin, null, srid),
                    new MeasurePoint(xmin, ymin, null, srid)
                ];
                geometry = new MeasureGeometry(
                    envelopeRing,
                    normalizedType,
                    srid,
                    [envelopeRing]);
                return true;
            }

            if (!root.TryGetProperty("rings", out var rings) ||
                rings.ValueKind != JsonValueKind.Array ||
                rings.GetArrayLength() == 0)
            {
                error = $"{parameterName} polygon must include rings.";
                return false;
            }

            var points = new List<MeasurePoint>();
            var parsedRings = new List<MeasurePoint[]>();
            foreach (var ring in rings.EnumerateArray())
            {
                if (ring.ValueKind != JsonValueKind.Array)
                {
                    error = $"{parameterName} polygon rings must be arrays of numeric [x, y] pairs.";
                    return false;
                }

                if (ring.GetArrayLength() == 0)
                {
                    error = $"{parameterName} polygon rings must not be empty.";
                    return false;
                }

                var ringPoints = TryReadRingPoints(ring, srid);
                if (ringPoints is null)
                {
                    error = $"{parameterName} polygon vertices must be finite numeric [x, y] pairs.";
                    return false;
                }

                if (ringPoints.Length < 4)
                {
                    error = $"{parameterName} polygon rings must include at least four coordinates.";
                    return false;
                }

                parsedRings.Add(ringPoints);
                points.AddRange(ringPoints);
            }

            if (points.Count < 4)
            {
                error = $"{parameterName} polygon must include at least four coordinates.";
                return false;
            }

            geometry = new MeasureGeometry([.. points], normalizedType, srid, parsedRings);
            return true;
        }
        catch (JsonException)
        {
            error = $"{parameterName} must be valid JSON.";
            return false;
        }
    }

    private static MeasurePoint[]? TryReadRingPoints(JsonElement ring, int? srid)
    {
        var points = new List<MeasurePoint>();
        foreach (var pair in ring.EnumerateArray())
        {
            if (pair.ValueKind != JsonValueKind.Array ||
                pair.GetArrayLength() < 2 ||
                pair[0].ValueKind != JsonValueKind.Number ||
                pair[1].ValueKind != JsonValueKind.Number)
            {
                return null;
            }

            if (!pair[0].TryGetDouble(out var x) || !pair[1].TryGetDouble(out var y) ||
                !double.IsFinite(x) || !double.IsFinite(y))
            {
                return null;
            }

            points.Add(new MeasurePoint(x, y, null, srid));
        }

        return points.ToArray();
    }

    private static ImageServerMeasureResponse BuildPointResponse(string? name, MeasurePoint point)
        => new()
        {
            Name = name,
            Point = new ImageServerMeasurePointResult { Value = ToResponsePoint(point) }
        };

    private async ValueTask<(ImageServerMeasureResponse? Response, string? Error)> BuildDistanceResponseAsync(
        string? name,
        MeasurePoint from,
        MeasurePoint to,
        string linearUnit,
        string angularUnit,
        CancellationToken cancellationToken)
    {
        var (distanceMeters, azimuthDegrees, error) = await ComputeGroundDistanceAndAzimuthAsync(
            from, to, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return (null, error);
        }

        var (distance, distanceUnit) = ConvertLinear(distanceMeters, linearUnit);
        var (angle, angleUnit) = ConvertAngular(azimuthDegrees, angularUnit);
        return (new ImageServerMeasureResponse
        {
            Name = name,
            Distance = CreateValue(distance, distanceUnit),
            AzimuthAngle = CreateValue(angle, angleUnit),
        }, null);
    }

    private async ValueTask<(double DistanceMeters, double AzimuthDegrees, string? Error)> ComputeGroundDistanceAndAzimuthAsync(
        MeasurePoint from,
        MeasurePoint to,
        CancellationToken cancellationToken)
    {
        var fromNormalized = await NormalizePointAsync(from, cancellationToken).ConfigureAwait(false);
        var toNormalized = await NormalizePointAsync(to, cancellationToken).ConfigureAwait(false);

        if (fromNormalized.Space == MeasureSpace.Geodesic && toNormalized.Space == MeasureSpace.Geodesic)
        {
            var distance = ImageServerMensurationMath.GeodesicDistanceMeters(
                fromNormalized.X, fromNormalized.Y, toNormalized.X, toNormalized.Y);
            var azimuth = ImageServerMensurationMath.InitialBearingDegrees(
                fromNormalized.X, fromNormalized.Y, toNormalized.X, toNormalized.Y);
            return (distance, azimuth, null);
        }

        var hasDistinctSrids = from.Srid.HasValue && to.Srid.HasValue && from.Srid.Value != to.Srid.Value;
        if (hasDistinctSrids || (fromNormalized.Space != toNormalized.Space && (!from.Srid.HasValue || !to.Srid.HasValue)))
        {
            return (0d, 0d, "Cross-SRID measurement requires a configured coordinate transform service.");
        }

        // Same projected CRS (or unknown SRID): planar fallback on the original coordinates,
        // with the CRS linear unit converted to meters (US survey-foot State Plane zones are
        // not metric).
        var metersPerUnit = await ResolveMetersPerUnitAsync(from.Srid ?? to.Srid, cancellationToken).ConfigureAwait(false);
        var planarDistance = ImageServerMensurationMath.PlanarDistanceMeters(from.X, from.Y, to.X, to.Y) * metersPerUnit;
        var planarAzimuth = ImageServerMensurationMath.PlanarBearingDegrees(from.X, from.Y, to.X, to.Y);
        return (planarDistance, planarAzimuth, null);
    }

    private async Task<IResult> MeasureShadowHeightAsync(
        HttpContext context,
        int layerId,
        RasterInfo raster,
        string? rasterName,
        MeasurePoint from,
        MeasurePoint to,
        string operation,
        string linearUnit,
        CancellationToken cancellationToken)
    {
        const string SunGeometryMissing =
            "Shadow-based height mensuration requires sun elevation/illumination metadata that is " +
            "not modeled for this raster.";

        var metadata = await _rasterStore.GetSensorMetadataAsync([raster.Id], cancellationToken).ConfigureAwait(false);
        var sensor = metadata.TryGetValue(raster.Id, out var meta) ? meta : raster.SensorMetadata;
        if (sensor is not { } resolvedSensor ||
            ImageServerSensorModel.TryReadSunGeometry(resolvedSensor) is not { } sun)
        {
            return StandardErrorHelpers.CreateNotImplemented(context, SunGeometryMissing);
        }

        var (shadowLengthMeters, _, distanceError) = await ComputeGroundDistanceAndAzimuthAsync(from, to, cancellationToken)
            .ConfigureAwait(false);
        if (distanceError is not null)
        {
            return StandardErrorHelpers.CreateNotImplemented(context, distanceError);
        }
        var heightMeters = ImageServerMensurationMath.ShadowHeightMeters(shadowLengthMeters, sun.SunElevationDegrees);
        var (height, unit) = ConvertLinear(heightMeters, linearUnit);

        var response = new ImageServerMeasureResponse
        {
            Name = rasterName,
            SensorName = resolvedSensor.SensorName ?? "Unknown",
            Height = CreateValue(height, unit),
        };

        ImageServerLog.MeasureCompleted(_logger, layerId, operation, 0);
        return Results.Json(response, ImageServerJsonContext.Default.ImageServerMeasureResponse);
    }

    private async ValueTask<ImageServerMeasureResponse> BuildAreaResponseAsync(
        string? name,
        MeasureGeometry geometry,
        string linearUnit,
        string areaUnit,
        CancellationToken cancellationToken)
    {
        var (rings, space) = await NormalizeRingsAsync(geometry, cancellationToken).ConfigureAwait(false);

        double areaSquareMeters;
        double perimeterMeters = 0d;
        if (space == MeasureSpace.Geodesic)
        {
            areaSquareMeters = ImageServerMensurationMath.GeodesicPolygonAreaSquareMeters(rings);
            foreach (var ring in rings)
            {
                perimeterMeters += GeodesicPerimeterMeters(ring);
            }
        }
        else
        {
            // Planar fallback: convert the CRS linear unit to meters (length scales by the
            // factor, area by its square).
            var metersPerUnit = await ResolveMetersPerUnitAsync(geometry.Srid, cancellationToken).ConfigureAwait(false);
            areaSquareMeters = ImageServerMensurationMath.PlanarPolygonAreaSquareMeters(rings) * metersPerUnit * metersPerUnit;
            foreach (var ring in rings)
            {
                perimeterMeters += PlanarPerimeterMeters(ring) * metersPerUnit;
            }
        }

        var (area, responseAreaUnit) = ConvertArea(areaSquareMeters, areaUnit);
        var (perimeter, responseLinearUnit) = ConvertLinear(perimeterMeters, linearUnit);
        return new ImageServerMeasureResponse
        {
            Name = name,
            Area = CreateValue(area, responseAreaUnit),
            Perimeter = CreateValue(perimeter, responseLinearUnit),
        };
    }

    // Height is the DEM elevation difference between the base and top, and a missing or uncovered DEM returns 501 rather than a fabricated height.
    private async Task<IResult> MeasureDemHeightAsync(
        HttpContext context,
        int layerId,
        RasterInfo raster,
        string? rasterName,
        MeasurePoint basePoint,
        MeasurePoint topPoint,
        string linearUnit,
        CancellationToken cancellationToken)
    {
        const string SensorMetadataMissing =
            "Height mensuration requires DEM/sensor metadata that is not modeled for this raster.";

        if (_elevationService is null)
        {
            return StandardErrorHelpers.CreateNotImplemented(context, SensorMetadataMissing);
        }

        var metadata = await _rasterStore.GetSensorMetadataAsync([raster.Id], cancellationToken).ConfigureAwait(false);
        var sensor = metadata.TryGetValue(raster.Id, out var meta) ? meta : raster.SensorMetadata;
        var demSource = sensor?.DemSource;
        if (string.IsNullOrWhiteSpace(demSource) ||
            !int.TryParse(demSource, NumberStyles.Integer, CultureInfo.InvariantCulture, out var demLayerId))
        {
            // No DEM modeled (or a non-layer-id source we cannot resolve yet): be honest with 501.
            return StandardErrorHelpers.CreateNotImplemented(context, SensorMetadataMissing);
        }

        if (await ImageServerCatalogSecurity.AuthorizeSecondaryLayerReadAsync(context, demLayerId, cancellationToken)
                .ConfigureAwait(false) is { } demAccessError)
        {
            return demAccessError;
        }

        ElevationPointResult baseElevation;
        ElevationPointResult topElevation;
        try
        {
            baseElevation = await _elevationService.QueryPointAsync(
                demLayerId, basePoint.X, basePoint.Y, basePoint.Srid, RasterMergeStrategy.Newest, cancellationToken)
                .ConfigureAwait(false);
            topElevation = await _elevationService.QueryPointAsync(
                demLayerId, topPoint.X, topPoint.Y, topPoint.Srid, RasterMergeStrategy.Newest, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ElevationQueryException ex)
        {
            ImageServerLog.InvalidMeasureParameters(_logger, layerId, ex.Message);
            return StandardErrorHelpers.CreateNotImplemented(context, SensorMetadataMissing);
        }

        if (baseElevation.Elevation is not { } baseValue || topElevation.Elevation is not { } topValue)
        {
            // The DEM does not cover one of the points: return 501 rather than a fabricated height.
            return StandardErrorHelpers.CreateNotImplemented(
                context,
                "Height mensuration could not sample the DEM at the supplied base/top points.");
        }

        var heightMeters = Math.Abs(topValue - baseValue);
        var (height, unit) = ConvertLinear(heightMeters, linearUnit);

        // sensor is guaranteed non-null here: demSource (= sensor?.DemSource) passed the
        // IsNullOrWhiteSpace check above, which is only possible when sensor is non-null.
        var sensorName = sensor!.SensorName ?? "Unknown";
        var response = new ImageServerMeasureResponse
        {
            Name = rasterName,
            SensorName = sensorName,
            Height = CreateValue(height, unit),
        };

        ImageServerLog.MeasureCompleted(_logger, layerId, "esriMensurationHeightFromBaseAndTop", 0);
        return Results.Json(response, ImageServerJsonContext.Default.ImageServerMeasureResponse);
    }

    private static bool IsSensorDependentOperation(string operation)
        => operation.ToLowerInvariant().Contains("3d", StringComparison.Ordinal);

    private static MeasurePoint CalculateCentroid(MeasureGeometry geometry, bool sridIsGeographic)
    {
        var sourceRings = geometry.Rings is { Count: > 0 } parsedRings
            ? parsedRings
            : [geometry.Points];

        var unwrapLongitudes = geometry.Srid is not null && sridIsGeographic;
        if (sourceRings.Count == 1)
        {
            var points = sourceRings[0];
            var singleRing = new (double X, double Y)[points.Length];
            for (var i = 0; i < points.Length; i++)
            {
                singleRing[i] = (points[i].X, points[i].Y);
            }

            var (cx, cy) = ImageServerMensurationMath.SignedAreaCentroid(singleRing, unwrapLongitudes);
            return new MeasurePoint(cx, cy, null, geometry.Srid);
        }

        var convertedRings = new (double X, double Y)[sourceRings.Count][];
        for (var r = 0; r < sourceRings.Count; r++)
        {
            var pts = sourceRings[r];
            var ring = new (double X, double Y)[pts.Length];
            for (var i = 0; i < pts.Length; i++)
            {
                ring[i] = (pts[i].X, pts[i].Y);
            }

            convertedRings[r] = ring;
        }

        var weightedX = 0d;
        var weightedY = 0d;
        var totalWeight = 0d;
        var exterior = convertedRings[0];
        var (referenceLon, _) = unwrapLongitudes
            ? ImageServerMensurationMath.SignedAreaCentroid(exterior, unwrapLongitudes: true)
            : (0d, 0d);
        for (var r = 0; r < convertedRings.Length; r++)
        {
            var ring = convertedRings[r];
            var area = ImageServerMensurationMath.PlanarRingAreaSquareMeters(ring, unwrapLongitudes);
            var sign = r > 0 && ImageServerMensurationMath.IsInteriorHoleRing(ring, exterior, unwrapLongitudes)
                ? -1d
                : 1d;
            var (rx, ry) = ImageServerMensurationMath.SignedAreaCentroid(ring, unwrapLongitudes);
            var alignedX = unwrapLongitudes
                ? referenceLon + Wgs84Vincenty.NormalizeLongitudeDelta(rx - referenceLon)
                : rx;
            weightedX += sign * area * alignedX;
            weightedY += sign * area * ry;
            totalWeight += sign * area;
        }

        if (Math.Abs(totalWeight) < 1e-12)
        {
            var (fallbackX, fallbackY) = ImageServerMensurationMath.SignedAreaCentroid(exterior, unwrapLongitudes);
            return new MeasurePoint(fallbackX, fallbackY, null, geometry.Srid);
        }

        var centroidX = weightedX / totalWeight;
        if (unwrapLongitudes)
        {
            centroidX = Wgs84Vincenty.WrapLongitude(centroidX);
        }

        return new MeasurePoint(centroidX, weightedY / totalWeight, null, geometry.Srid);
    }

    private static double GeodesicPerimeterMeters((double X, double Y)[] ring)
    {
        if (ring.Length < 2)
        {
            return 0d;
        }

        var total = 0d;
        for (var i = 1; i < ring.Length; i++)
        {
            total += ImageServerMensurationMath.GeodesicDistanceMeters(
                ring[i - 1].X, ring[i - 1].Y, ring[i].X, ring[i].Y);
        }

        if (Math.Abs(ring[0].X - ring[^1].X) > 1e-12 || Math.Abs(ring[0].Y - ring[^1].Y) > 1e-12)
        {
            total += ImageServerMensurationMath.GeodesicDistanceMeters(
                ring[^1].X, ring[^1].Y, ring[0].X, ring[0].Y);
        }

        return total;
    }

    private async ValueTask<double> ResolveMetersPerUnitAsync(int? srid, CancellationToken cancellationToken)
    {
        if (srid is not int wkid)
        {
            return 1d;
        }

        if (_geographicSridClassifier is not null)
        {
            var factor = await _geographicSridClassifier
                .TryResolveLinearUnitFactorAsync(wkid, cancellationToken)
                .ConfigureAwait(false);
            if (factor is double resolved)
            {
                return resolved;
            }
        }

        return CoordinateTransformer.LinearUnitToMeters(wkid);
    }

    private static double PlanarPerimeterMeters((double X, double Y)[] ring)
    {
        if (ring.Length < 2)
        {
            return 0d;
        }

        var total = 0d;
        for (var i = 1; i < ring.Length; i++)
        {
            total += ImageServerMensurationMath.PlanarDistanceMeters(
                ring[i - 1].X, ring[i - 1].Y, ring[i].X, ring[i].Y);
        }

        if (Math.Abs(ring[0].X - ring[^1].X) > 1e-12 || Math.Abs(ring[0].Y - ring[^1].Y) > 1e-12)
        {
            total += ImageServerMensurationMath.PlanarDistanceMeters(
                ring[^1].X, ring[^1].Y, ring[0].X, ring[0].Y);
        }

        return total;
    }

    private async ValueTask<(double X, double Y, MeasureSpace Space)> NormalizePointAsync(
        MeasurePoint point,
        CancellationToken cancellationToken)
    {
        if (point.Srid is int srid)
        {
            var sridIsGeographic = await ResolveSridIsGeographicAsync(srid, cancellationToken).ConfigureAwait(false);
            if (ImageServerMensurationMath.TryConvertToLonLat(point.X, point.Y, srid, sridIsGeographic, out var lon, out var lat))
            {
                return (lon, lat, MeasureSpace.Geodesic);
            }

            if (_transformService is not null)
            {
                var transformed = await _transformService
                    .TransformPointAsync(point.X, point.Y, srid, 4326, cancellationToken)
                    .ConfigureAwait(false);
                if (transformed.HasValue)
                {
                    return (transformed.Value.X, transformed.Value.Y, MeasureSpace.Geodesic);
                }
            }
        }

        return (point.X, point.Y, MeasureSpace.PlanarMeters);
    }

    private async ValueTask<((double X, double Y)[][] Rings, MeasureSpace Space)> NormalizeRingsAsync(
        MeasureGeometry geometry,
        CancellationToken cancellationToken)
    {
        var sourceRings = geometry.Rings is { Count: > 0 } parsedRings
            ? parsedRings
            : [geometry.Points];

        var normalizedRings = new (double X, double Y)[sourceRings.Count][];
        var space = MeasureSpace.PlanarMeters;
        for (var i = 0; i < sourceRings.Count; i++)
        {
            var (coordinates, ringSpace) = await NormalizeSingleRingAsync(
                sourceRings[i], geometry.Srid, cancellationToken).ConfigureAwait(false);
            normalizedRings[i] = coordinates;
            if (i == 0)
            {
                space = ringSpace;
            }
            else if (ringSpace != space)
            {
                // Keep every ring in the same coordinate space instead of mixing degrees and meters.
                var planarRings = new (double X, double Y)[sourceRings.Count][];
                for (var r = 0; r < sourceRings.Count; r++)
                {
                    planarRings[r] = ToPlanarPoints(sourceRings[r]);
                }

                return (planarRings, MeasureSpace.PlanarMeters);
            }
        }

        return (normalizedRings, space);
    }

    private static (double X, double Y)[] ToPlanarPoints(MeasurePoint[] points)
    {
        var planar = new (double X, double Y)[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            planar[i] = (points[i].X, points[i].Y);
        }

        return planar;
    }

    private async ValueTask<((double X, double Y)[] Coordinates, MeasureSpace Space)> NormalizeSingleRingAsync(
        MeasurePoint[] points,
        int? geometrySrid,
        CancellationToken cancellationToken)
    {
        if (geometrySrid is int srid)
        {
            var sridIsGeographic = await ResolveSridIsGeographicAsync(srid, cancellationToken).ConfigureAwait(false);
            if (points.Length > 0 &&
                ImageServerMensurationMath.TryConvertToLonLat(points[0].X, points[0].Y, srid, sridIsGeographic, out _, out _))
            {
                var coordinates = new (double X, double Y)[points.Length];
                for (var i = 0; i < points.Length; i++)
                {
                    ImageServerMensurationMath.TryConvertToLonLat(points[i].X, points[i].Y, srid, sridIsGeographic, out var lon, out var lat);
                    coordinates[i] = (lon, lat);
                }

                return (coordinates, MeasureSpace.Geodesic);
            }

            if (_transformService is not null && points.Length > 0)
            {
                var xs = new double[points.Length];
                var ys = new double[points.Length];
                for (var i = 0; i < points.Length; i++)
                {
                    xs[i] = points[i].X;
                    ys[i] = points[i].Y;
                }

                if (await _transformService.TransformPointsAsync(xs, ys, srid, 4326, cancellationToken).ConfigureAwait(false))
                {
                    var coordinates = new (double X, double Y)[points.Length];
                    for (var i = 0; i < points.Length; i++)
                    {
                        coordinates[i] = (xs[i], ys[i]);
                    }

                    return (coordinates, MeasureSpace.Geodesic);
                }
            }
        }

        return (ToPlanarPoints(points), MeasureSpace.PlanarMeters);
    }

    private static ImageServerMeasureValue CreateValue(double value, string unit)
        => new()
        {
            Value = value,
            DisplayValue = value.ToString("G17", CultureInfo.InvariantCulture),
            Unit = unit
        };

    private static (double Value, string Unit) ConvertLinear(double meters, string requestedUnit)
    {
        var (unit, metersPerUnit) = requestedUnit.ToLowerInvariant() switch
        {
            "esriinches" => ("esriInches", 0.0254d),
            "esrifeet" => ("esriFeet", 0.3048d),
            "esriyards" => ("esriYards", 0.9144d),
            "esrimiles" => ("esriMiles", 1609.344d),
            "esrinauticalmiles" => ("esriNauticalMiles", 1852d),
            "esrimillimeters" => ("esriMillimeters", 0.001d),
            "esricentimeters" => ("esriCentimeters", 0.01d),
            "esridecimeters" => ("esriDecimeters", 0.1d),
            "esrikilometers" => ("esriKilometers", 1000d),
            _ => ("esriMeters", 1d)
        };

        return (meters / metersPerUnit, unit);
    }

    private static (double Value, string Unit) ConvertArea(double squareMeters, string requestedUnit)
    {
        var (unit, squareMetersPerUnit) = requestedUnit.ToLowerInvariant() switch
        {
            "esrisquareinches" => ("esriSquareInches", 0.00064516d),
            "esrisquarefeet" => ("esriSquareFeet", 0.09290304d),
            "esrisquareyards" => ("esriSquareYards", 0.83612736d),
            "esriacres" => ("esriAcres", 4046.8564224d),
            "esrisquaremiles" => ("esriSquareMiles", 2589988.110336d),
            "esrisquaremillimeters" => ("esriSquareMillimeters", 0.000001d),
            "esrisquarecentimeters" => ("esriSquareCentimeters", 0.0001d),
            "esrisquaredecimeters" => ("esriSquareDecimeters", 0.01d),
            "esriares" => ("esriAres", 100d),
            "esrihectares" => ("esriHectares", 10000d),
            "esrisquarekilometers" => ("esriSquareKilometers", 1_000_000d),
            _ => ("esriSquareMeters", 1d)
        };

        return (squareMeters / squareMetersPerUnit, unit);
    }

    private static (double Value, string Unit) ConvertAngular(double degrees, string requestedUnit)
        => requestedUnit.Equals("esriDURadians", StringComparison.OrdinalIgnoreCase)
            ? (DegreesToRadians(degrees), "esriDURadians")
            : (degrees, "esriDUDecimalDegrees");

    private static ImageServerMeasurePoint ToResponsePoint(MeasurePoint point)
        => new()
        {
            X = point.X,
            Y = point.Y,
            Z = point.Z,
            SpatialReference = point.Srid.HasValue
                ? new SpatialReference { Wkid = point.Srid.Value, LatestWkid = point.Srid.Value }
                : null
        };

    private static string? NormalizeGeometryType(string value)
    {
        return value.ToLowerInvariant() switch
        {
            "esrigeometrypoint" => "esriGeometryPoint",
            "esrigeometrypolygon" => "esriGeometryPolygon",
            "esrigeometryenvelope" => "esriGeometryEnvelope",
            _ => null
        };
    }

    private static bool TryGetJsonDouble(JsonElement element, string propertyName, out double value)
    {
        value = 0d;
        return element.TryGetProperty(propertyName, out var property) &&
               property.ValueKind == JsonValueKind.Number &&
               property.TryGetDouble(out value) &&
               double.IsFinite(value);
    }

    private static double DegreesToRadians(double degrees)
        => degrees * Math.PI / 180d;
}
