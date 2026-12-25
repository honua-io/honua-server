// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Exceptions;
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
    internal const string OperationPoint = "esriMensurationPoint";
    internal const string OperationDistanceAndAngle = "esriMensurationDistanceAndAngle";
    internal const string OperationAreaAndPerimeter = "esriMensurationAreaAndPerimeter";
    internal const string OperationCentroid = "esriMensurationCentroid";
    internal const string OperationHeightFromBaseAndTopShadow = "esriMensurationHeightFromBaseAndTopShadow";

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
            if ((string.Equals(operation, OperationHeightFromBaseAndTopShadow, StringComparison.OrdinalIgnoreCase) ||
                    normalizedOperation == "esrimensurationheightfromtopandtopshadow")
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

            var (response, operationError) = operation switch
            {
                _ when string.Equals(operation, OperationPoint, StringComparison.OrdinalIgnoreCase) => (BuildPointResponse(rasterName, fromGeometry.Points[0]), (string?)null),
                _ when string.Equals(operation, OperationDistanceAndAngle, StringComparison.OrdinalIgnoreCase) => await BuildDistanceResponseAsync(
                    rasterName, fromGeometry.Points[0], toGeometry!.Value.Points[0], linearUnit, angularUnit, cancellationToken).ConfigureAwait(false),
                _ when string.Equals(operation, OperationAreaAndPerimeter, StringComparison.OrdinalIgnoreCase) => (await BuildAreaResponseAsync(
                    rasterName, fromGeometry, linearUnit, areaUnit, cancellationToken).ConfigureAwait(false), (string?)null),
                _ when string.Equals(operation, OperationCentroid, StringComparison.OrdinalIgnoreCase) => (BuildPointResponse(
                    rasterName,
                    CalculateCentroid(
                        fromGeometry,
                        fromGeometry.Srid is int centroidSrid
                            && await ResolveSridIsGeographicAsync(centroidSrid, cancellationToken).ConfigureAwait(false),
                        new MensurationBudget(cancellationToken))), (string?)null),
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
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        catch (MensurationLimitException ex)
        {
            ImageServerLog.InvalidMeasureParameters(_logger, layerId, ex.Message);
            return StandardErrorHelpers.CreateBadRequest(context, ex.Message);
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
        var fromInput = new MeasureGeometryInput
        {
            Raw = ImageServerRequestValues.GetString(values, "fromGeometry"),
            GeometryType = geometryType,
            ServiceSrid = serviceSrid,
            ParameterName = "fromGeometry",
        };
        var fromResult = ImageServerMeasureGeometryParser.ParseGeometry(fromInput);
        if (!fromResult.IsValid)
        {
            error = fromResult.Error;
            return false;
        }

        fromGeometry = fromResult.Geometry;

        var normalizedOperation = operation.ToLowerInvariant();
        var requiresToGeometry =
            string.Equals(operation, OperationDistanceAndAngle, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(operation, OperationHeightFromBaseAndTopShadow, StringComparison.OrdinalIgnoreCase) ||
            normalizedOperation is "esrimensurationdistanceandangle3d" or
            "esrimensurationheightfrombaseandtop" or
            "esrimensurationheightfromtopandtopshadow";
        if (requiresToGeometry)
        {
            var toInput = new MeasureGeometryInput
            {
                Raw = ImageServerRequestValues.GetString(values, "toGeometry"),
                GeometryType = geometryType,
                ServiceSrid = serviceSrid,
                ParameterName = "toGeometry",
            };
            var toResult = ImageServerMeasureGeometryParser.ParseGeometry(toInput);
            if (!toResult.IsValid)
            {
                error = toResult.Error;
                return false;
            }

            toGeometry = toResult.Geometry;
        }

        return TryValidateGeometryForOperation(normalizedOperation, fromGeometry.GeometryType, out error);
    }

    private static bool TryValidateGeometryForOperation(
        string normalizedOperation,
        string geometryType,
        out string? error)
    {
        if ((string.Equals(normalizedOperation, OperationPoint, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(normalizedOperation, OperationDistanceAndAngle, StringComparison.OrdinalIgnoreCase) ||
             normalizedOperation is "esrimensurationpoint3d" or "esrimensurationdistanceandangle3d") &&
            !string.Equals(geometryType, "esriGeometryPoint", StringComparison.OrdinalIgnoreCase))
        {
            error = "Point mensuration operations require geometryType=esriGeometryPoint.";
            return false;
        }

        if ((string.Equals(normalizedOperation, OperationAreaAndPerimeter, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(normalizedOperation, OperationCentroid, StringComparison.OrdinalIgnoreCase) ||
             normalizedOperation is "esrimensurationareaandperimeter3d" or "esrimensurationcentroid3d") &&
            string.Equals(geometryType, "esriGeometryPoint", StringComparison.OrdinalIgnoreCase))
        {
            error = "Area, perimeter, and centroid mensuration require polygon or envelope geometry.";
            return false;
        }

        error = null;
        return true;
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

        var sensorSun = await ResolveSunGeometryAsync(raster, cancellationToken).ConfigureAwait(false);
        if (sensorSun is not { } resolved)
        {
            return StandardErrorHelpers.CreateNotImplemented(context, SunGeometryMissing);
        }

        var (shadowLengthMeters, _, distanceError) = await ComputeGroundDistanceAndAzimuthAsync(from, to, cancellationToken)
            .ConfigureAwait(false);
        if (distanceError is not null)
        {
            return StandardErrorHelpers.CreateNotImplemented(context, distanceError);
        }

        var heightMeters = ImageServerMensurationMath.ShadowHeightMeters(shadowLengthMeters, resolved.Sun.SunElevationDegrees);
        var (height, unit) = ConvertLinear(heightMeters, linearUnit);
        var response = new ImageServerMeasureResponse
        {
            Name = rasterName,
            SensorName = resolved.SensorName,
            Height = CreateValue(height, unit),
        };

        ImageServerLog.MeasureCompleted(_logger, layerId, operation, 0);
        return Results.Json(response, ImageServerJsonContext.Default.ImageServerMeasureResponse);
    }

    private async Task<(string SensorName, SunGeometry Sun)?> ResolveSunGeometryAsync(
        RasterInfo raster,
        CancellationToken cancellationToken)
    {
        var metadata = await _rasterStore.GetSensorMetadataAsync([raster.Id], cancellationToken).ConfigureAwait(false);
        var sensor = metadata.TryGetValue(raster.Id, out var meta) ? meta : raster.SensorMetadata;
        if (sensor is not { } resolvedSensor ||
            ImageServerSensorModel.TryReadSunGeometry(resolvedSensor) is not { } sun)
        {
            return null;
        }

        return (resolvedSensor.SensorName ?? "Unknown", sun);
    }

    private async ValueTask<ImageServerMeasureResponse> BuildAreaResponseAsync(
        string? name,
        MeasureGeometry geometry,
        string linearUnit,
        string areaUnit,
        CancellationToken cancellationToken)
    {
        var (rings, space) = await NormalizeRingsAsync(geometry, cancellationToken).ConfigureAwait(false);

        var budget = new MensurationBudget(cancellationToken);
        double areaSquareMeters;
        double perimeterMeters;
        if (space == MeasureSpace.Geodesic)
        {
            areaSquareMeters = ImageServerMensurationMath.GeodesicPolygonAreaSquareMeters(rings, budget);
            perimeterMeters = rings.Sum(GeodesicPerimeterMeters);
        }
        else
        {
            // Planar fallback: convert the CRS linear unit to meters (length scales by the
            // factor, area by its square).
            var metersPerUnit = await ResolveMetersPerUnitAsync(geometry.Srid, cancellationToken).ConfigureAwait(false);
            areaSquareMeters = ImageServerMensurationMath.PlanarPolygonAreaSquareMeters(rings, budget) * metersPerUnit * metersPerUnit;
            perimeterMeters = rings.Sum(PlanarPerimeterMeters) * metersPerUnit;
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

    private static MeasurePoint CalculateCentroid(
        MeasureGeometry geometry,
        bool sridIsGeographic,
        MensurationBudget budget)
    {
        var sourceRings = geometry.Rings is { Count: > 0 } parsedRings
            ? parsedRings
            : [geometry.Points];

        var unwrapLongitudes = geometry.Srid is not null && sridIsGeographic;
        if (sourceRings.Count == 1)
        {
            var singleRing = ToPlanarPoints(sourceRings[0]);
            var (cx, cy) = ImageServerMensurationMath.SignedAreaCentroid(singleRing, unwrapLongitudes);
            return new MeasurePoint { X = cx, Y = cy, Srid = geometry.Srid };
        }

        var convertedRings = new (double X, double Y)[sourceRings.Count][];
        for (var r = 0; r < sourceRings.Count; r++)
        {
            convertedRings[r] = ToPlanarPoints(sourceRings[r]);
        }

        var (centroidX, centroidY) = ComputeWeightedPolygonCentroid(convertedRings, unwrapLongitudes, budget);
        return new MeasurePoint { X = centroidX, Y = centroidY, Srid = geometry.Srid };
    }

    private static (double X, double Y) ComputeWeightedPolygonCentroid(
        (double X, double Y)[][] convertedRings,
        bool unwrapLongitudes,
        MensurationBudget budget)
    {
        var weightedX = 0d;
        var weightedY = 0d;
        var totalWeight = 0d;
        var exterior = convertedRings[0];
        ImageServerMensurationMath.ExteriorRing exteriorRing = unwrapLongitudes
            ? new ImageServerMensurationMath.GeographicExteriorRing(exterior)
            : new ImageServerMensurationMath.PlanarExteriorRing(exterior);
        var (referenceLon, _) = unwrapLongitudes
            ? ImageServerMensurationMath.SignedAreaCentroid(exterior, unwrapLongitudes: true)
            : (0d, 0d);
        for (var r = 0; r < convertedRings.Length; r++)
        {
            var ring = convertedRings[r];
            var area = unwrapLongitudes
                ? ImageServerMensurationMath.PlanarRingAreaSquareMetersUnwrapped(ring)
                : ImageServerMensurationMath.PlanarRingAreaSquareMeters(ring);
            var sign = r > 0 && exteriorRing.HasHole(ring, budget)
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
            return ImageServerMensurationMath.SignedAreaCentroid(exterior, unwrapLongitudes);
        }

        var centroidX = weightedX / totalWeight;
        if (unwrapLongitudes)
        {
            centroidX = Wgs84Vincenty.WrapLongitude(centroidX);
        }

        return (centroidX, weightedY / totalWeight);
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

    // Points holds the vertices of every ring in order, so one conversion covers the whole polygon.
    private async ValueTask<((double X, double Y)[][] Rings, MeasureSpace Space)> NormalizeRingsAsync(
        MeasureGeometry geometry,
        CancellationToken cancellationToken)
    {
        var (vertices, space) = await NormalizeVerticesAsync(
            geometry.Points, geometry.Srid, cancellationToken).ConfigureAwait(false);
        if (geometry.Rings is not { Count: > 0 } sourceRings)
        {
            return ([vertices], space);
        }

        var rings = new (double X, double Y)[sourceRings.Count][];
        var start = 0;
        for (var i = 0; i < rings.Length; i++)
        {
            var end = start + sourceRings[i].Length;
            rings[i] = vertices[start..end];
            start = end;
        }

        return (rings, space);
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

    private async ValueTask<((double X, double Y)[] Coordinates, MeasureSpace Space)> NormalizeVerticesAsync(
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

    private static double DegreesToRadians(double degrees)
        => degrees * Math.PI / 180d;
}
