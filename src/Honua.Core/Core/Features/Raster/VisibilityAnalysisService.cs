// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.Raster;

public sealed class VisibilityAnalysisService
{
    private const int Wgs84Srid = SpatialConstants.DefaultSrid;

    public const int DefaultLineOfSightSampleCount = 128;

    // Caps the request independently of ProfileSamplingOptions.MaxSampleCount, so one call cannot drive an unbounded sampling query.
    public const int MaxLineOfSightSampleCount = 2048;

    public const int DefaultRayCount = 120;

    public const int MinRayCount = 8;

    public const int MaxRayCount = 720;

    public const int DefaultSamplesPerRay = 64;

    public const int MaxSamplesPerRay = 512;

    public const int MaxConcurrentRayQueries = 8;

    public const double MeanEarthRadiusMeters = 6_371_008.8;

    public const double DefaultRefractionCoefficient = 0.13;

    private readonly IElevationService _elevationService;

    public VisibilityAnalysisService(IElevationService elevationService)
    {
        _elevationService = elevationService ?? throw new ArgumentNullException(nameof(elevationService));
    }

    public async Task<LineOfSightResult> ComputeLineOfSightAsync(
        int layerId,
        VisibilityPoint observer,
        VisibilityPoint target,
        int? sampleCount,
        RasterMergeStrategy mergeStrategy,
        CancellationToken cancellationToken = default)
    {
        var resolvedSampleCount = sampleCount is { } count && count >= 2
            ? Math.Min(count, MaxLineOfSightSampleCount)
            : DefaultLineOfSightSampleCount;

        var profile = await SampleLineAsync(
            layerId,
            observer.Longitude,
            observer.Latitude,
            target.Longitude,
            target.Latitude,
            resolvedSampleCount,
            mergeStrategy,
            cancellationToken).ConfigureAwait(false);

        var samples = profile.Samples;
        if (samples.Length < 2)
        {
            throw new ElevationQueryException(
                ElevationFailureKind.InvalidGeometry,
                "Line of sight requires at least two profile samples.");
        }

        // The observer and target ground elevations anchor the whole sight line.
        // When either endpoint resolves to no-data (a no-data pixel or a point
        // outside the raster coverage) we cannot fabricate a ground/eye height:
        // coercing to 0.0 (sea level) silently invents terrain and tends to
        // report a bogus visible=true. Fail the request the same way the
        // elevation profile path signals missing terrain so the endpoint maps it
        // to an unambiguous error rather than a fabricated answer.
        if (samples[0].Elevation is not { } observerGround)
        {
            throw new ElevationQueryException(
                ElevationFailureKind.SourceUnavailable,
                "Observer position has no elevation data (no-data pixel or outside raster coverage); line of sight is indeterminate.");
        }

        if (samples[^1].Elevation is not { } targetGround)
        {
            throw new ElevationQueryException(
                ElevationFailureKind.SourceUnavailable,
                "Target position has no elevation data (no-data pixel or outside raster coverage); line of sight is indeterminate.");
        }

        var observerHeight = observerGround + observer.HeightOffsetMeters;
        var targetHeight = targetGround + target.HeightOffsetMeters;
        var totalDistance = profile.LineLengthMeters;

        var (visible, obstructionIndex, hasNoData) = EvaluateSightLine(
            samples,
            observerHeight,
            targetHeight,
            totalDistance);

        LineOfSightObstruction? obstruction = null;
        if (!visible && obstructionIndex >= 0)
        {
            var sample = samples[obstructionIndex];
            var fraction = totalDistance > 0 ? sample.DistanceMeters / totalDistance : 0.0;
            var (lon, lat) = SceneAnalysisService.InterpolateGeodesic(
                observer.Longitude,
                observer.Latitude,
                target.Longitude,
                target.Latitude,
                fraction);

            obstruction = new LineOfSightObstruction
            {
                Longitude = lon,
                Latitude = lat,
                Elevation = sample.Elevation ?? observerGround,
                DistanceMeters = sample.DistanceMeters
            };
        }

        return new LineOfSightResult
        {
            LayerId = layerId,
            Visible = visible,
            Obstruction = obstruction,
            ObserverGroundElevation = observerGround,
            ObserverElevation = observerHeight,
            TargetGroundElevation = targetGround,
            TargetElevation = targetHeight,
            DistanceMeters = totalDistance,
            SampleCount = samples.Length,
            HasNoDataSamples = hasNoData
        };
    }

    public async Task<ViewshedResult> ComputeViewshedAsync(
        int layerId,
        VisibilityPoint observer,
        ViewshedOptions options,
        RasterMergeStrategy mergeStrategy,
        CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(options.RadiusMeters) || options.RadiusMeters <= 0)
        {
            throw new ElevationQueryException(
                ElevationFailureKind.InvalidGeometry,
                "Viewshed radius must be a positive finite distance in meters.");
        }

        var rayCount = Math.Clamp(options.RayCount ?? DefaultRayCount, MinRayCount, MaxRayCount);
        var samplesPerRay = Math.Clamp(options.SamplesPerRay ?? DefaultSamplesPerRay, 2, MaxSamplesPerRay);

        var rayTargets = new (double Azimuth, double EndLon, double EndLat)[rayCount];
        for (var ray = 0; ray < rayCount; ray++)
        {
            var azimuth = ray * 360.0 / rayCount;
            var (endLon, endLat) = RasterAnalysisGeometry.DestinationPoint(
                (observer.Longitude, observer.Latitude),
                azimuth,
                options.RadiusMeters);
            rayTargets[ray] = (azimuth, endLon, endLat);
        }

        // Probe ray 0 first so dataset/CRS failures abort before fanning out, then
        // sample remaining rays with bounded concurrency to keep DB pool pressure flat.
        var profiles = new ElevationProfileResult[rayCount];
        profiles[0] = await SampleLineAsync(
            layerId,
            observer.Longitude,
            observer.Latitude,
            rayTargets[0].EndLon,
            rayTargets[0].EndLat,
            samplesPerRay + 1,
            mergeStrategy,
            cancellationToken).ConfigureAwait(false);

        if (rayCount > 1)
        {
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = MaxConcurrentRayQueries,
                CancellationToken = cancellationToken
            };
            await Parallel.ForEachAsync(Enumerable.Range(1, rayCount - 1), parallelOptions, async (ray, ct) =>
            {
                profiles[ray] = await SampleLineAsync(
                    layerId,
                    observer.Longitude,
                    observer.Latitude,
                    rayTargets[ray].EndLon,
                    rayTargets[ray].EndLat,
                    samplesPerRay + 1,
                    mergeStrategy,
                    ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        double? observerGround = null;
        var observerHeight = 0.0;
        var observerNoData = true;
        var samples = new List<ViewshedSample>(rayCount * samplesPerRay);
        var visibleCount = 0;

        for (var ray = 0; ray < rayCount; ray++)
        {
            var (azimuth, endLon, endLat) = rayTargets[ray];
            var profile = profiles[ray];

            var raySamples = profile.Samples;
            if (raySamples.Length == 0)
            {
                continue;
            }

            if (observerGround is null)
            {
                observerGround = raySamples[0].Elevation;
                observerNoData = !raySamples[0].Elevation.HasValue;
                observerHeight = (observerGround ?? 0.0) + options.ObserverHeightOffsetMeters;
            }

            // Cumulative max vertical angle along the ray. A sample is visible
            // when its own vertical angle (from the observer eye to the target,
            // including the target height offset) meets or exceeds the maximum
            // vertical angle of all closer terrain along the ray.
            var maxAngle = double.NegativeInfinity;
            for (var i = 1; i < raySamples.Length; i++)
            {
                var sample = raySamples[i];
                var distance = sample.DistanceMeters;
                if (distance <= 0)
                {
                    continue;
                }

                var fraction = profile.LineLengthMeters > 0
                    ? distance / profile.LineLengthMeters
                    : 0.0;
                var (lon, lat) = SceneAnalysisService.InterpolateGeodesic(
                    observer.Longitude,
                    observer.Latitude,
                    endLon,
                    endLat,
                    fraction);

                bool visible;
                if (!sample.Elevation.HasValue)
                {
                    // No-data terrain does not occlude and is not itself a
                    // visible surface target.
                    visible = false;
                }
                else
                {
                    var curvatureDrop = ComputeCurvatureAndRefractionDropMeters(distance);
                    var adjustedElevation = sample.Elevation.Value + curvatureDrop;
                    var terrainAngle = Math.Atan2(adjustedElevation - observerHeight, distance);
                    var targetAngle = Math.Atan2(
                        adjustedElevation + options.TargetHeightOffsetMeters - observerHeight,
                        distance);
                    visible = targetAngle >= maxAngle;
                    if (terrainAngle > maxAngle)
                    {
                        maxAngle = terrainAngle;
                    }
                }

                if (visible)
                {
                    visibleCount++;
                }

                samples.Add(new ViewshedSample
                {
                    Longitude = lon,
                    Latitude = lat,
                    AzimuthDegrees = azimuth,
                    DistanceMeters = distance,
                    Elevation = sample.Elevation,
                    Visible = visible
                });
            }
        }

        return new ViewshedResult
        {
            LayerId = layerId,
            ObserverGroundElevation = observerGround ?? 0.0,
            ObserverElevation = observerHeight,
            RadiusMeters = options.RadiusMeters,
            RayCount = rayCount,
            SamplesPerRay = samplesPerRay,
            Samples = samples.ToArray(),
            VisibleSampleCount = visibleCount,
            ObserverNoData = observerNoData
        };
    }

    internal static (bool Visible, int ObstructionIndex, bool HasNoData) EvaluateSightLine(
        ElevationSample[] samples,
        double observerHeight,
        double targetHeight,
        double totalDistance)
    {
        var hasNoData = false;
        var adjustedTargetHeight = targetHeight + ComputeCurvatureAndRefractionDropMeters(totalDistance);

        // Compare each intermediate terrain sample against the straight sight
        // line in the observer's tangent frame (where both intermediate terrain
        // and the target drop by Earth curvature + atmospheric refraction).
        for (var i = 1; i < samples.Length - 1; i++)
        {
            var sample = samples[i];
            if (!sample.Elevation.HasValue)
            {
                hasNoData = true;
                continue;
            }

            var fraction = totalDistance > 0 ? sample.DistanceMeters / totalDistance : 0.0;
            var sightHeight = observerHeight + (adjustedTargetHeight - observerHeight) * fraction;
            var adjustedElevation = sample.Elevation.Value + ComputeCurvatureAndRefractionDropMeters(sample.DistanceMeters);

            // Small tolerance so floating-point noise on flat terrain does not
            // register a phantom obstruction.
            if (adjustedElevation > sightHeight + ObstructionToleranceMeters)
            {
                return (false, i, hasNoData);
            }
        }

        return (true, -1, hasNoData);
    }

    internal static double ComputeCurvatureAndRefractionDropMeters(
        double distanceMeters,
        double refractionCoefficient = DefaultRefractionCoefficient)
    {
        if (distanceMeters <= 0d || !double.IsFinite(distanceMeters))
        {
            return 0d;
        }

        return -(distanceMeters * distanceMeters * (1.0 - refractionCoefficient)) / (2.0 * MeanEarthRadiusMeters);
    }

    private const double ObstructionToleranceMeters = 1e-6;

    private Task<ElevationProfileResult> SampleLineAsync(
        int layerId,
        double startLon,
        double startLat,
        double endLon,
        double endLat,
        int sampleCount,
        RasterMergeStrategy mergeStrategy,
        CancellationToken cancellationToken)
    {
        var lineWkb = RasterAnalysisGeometry.BuildLineWkb((startLon, startLat), (endLon, endLat));
        var options = new ProfileSamplingOptions
        {
            SampleCount = sampleCount,
            IntervalMeters = null,
            DefaultSampleCount = sampleCount,
            MaxSampleCount = Math.Max(sampleCount, 2)
        };

        return _elevationService.QueryProfileAsync(
            layerId,
            lineWkb,
            Wgs84Srid,
            options,
            mergeStrategy,
            cancellationToken);
    }
}
