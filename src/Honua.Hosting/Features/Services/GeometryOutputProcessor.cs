// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Geometries;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Implementation;
using NetTopologySuite.Simplify;

namespace Honua.Infrastructure.Services;

// Simplification tolerance is meters for WGS84 and Web Mercator and is skipped for any other unit.
internal static class GeometryOutputProcessor
{
    internal const int MaxTopologyPreservingSimplifySequenceVertices = 2_000;
    internal const long MaxLineSimplifyDistanceChecks = 2_000_000;
    private const double EarthRadiusMeters = 6_378_137d;
    private static readonly CoordinatePrecisionFilter[] PrecisionFilters =
        Enumerable.Range(0, 16).Select(static digits => new CoordinatePrecisionFilter(digits)).ToArray();
    private static readonly PlanarPrecisionFilter[] PlanarPrecisionFilters =
        Enumerable.Range(0, 16).Select(static digits => new PlanarPrecisionFilter(digits)).ToArray();

    internal static int GetPrecision(GeometryLimits limits)
        => Math.Min(limits.MaxCoordinatePrecision, PrecisionFilters.Length - 1);

    internal static double RoundOrdinate(double value, int precision)
        => precision < 0 ? value : Math.Round(value, precision, MidpointRounding.AwayFromZero);

    public static Geometry? ApplyLimits(Geometry? geometry, GeometryLimits limits)
        => ApplyLimits(geometry, limits, (static shared => (Geometry)shared.Copy(), GetPrecisionFilters(limits)));

    // For a geometry the caller decoded itself and shares with no one: coordinates are rounded in place.
    public static Geometry? ApplyLimitsInPlace(Geometry? owned, GeometryLimits limits)
        => ApplyLimits(owned, limits, (static geometry => geometry, GetPrecisionFilters(limits)));

    // GeoServices REST: geometryPrecision "applies to x- and y-values only (not m- or z-values)".
    public static Geometry? ApplyGeoServicesLimitsInPlace(Geometry? owned, GeometryLimits limits)
        => ApplyLimits(owned, limits, (static geometry => geometry, PlanarPrecisionFilters));

    private static PlanarPrecisionFilter[] GetPrecisionFilters(GeometryLimits limits)
        => limits is RequestGeometryLimits { RoundPlanarOnly: true }
            ? PlanarPrecisionFilters
            : PrecisionFilters;

    private static Geometry? ApplyLimits(
        Geometry? geometry,
        GeometryLimits limits,
        (Func<Geometry, Geometry> Writable, PlanarPrecisionFilter[] Filters) rounding)
    {
        if (geometry == null || geometry.IsEmpty)
        {
            return geometry;
        }

        var processed = geometry;

        var simplifyTolerance = ResolveSimplifyTolerance(processed, limits);
        if (simplifyTolerance.HasValue)
        {
            var shouldSimplify = limits.MaxVerticesPerGeometry <= 0 ||
                processed.NumPoints > limits.MaxVerticesPerGeometry;
            if (shouldSimplify)
            {
                processed = SimplifySafely(processed, simplifyTolerance.Value);
            }
        }

        var precision = GetPrecision(limits);
        if (precision >= 0)
        {
            processed = rounding.Writable(processed);
            processed.Apply(rounding.Filters[precision]);
        }

        return processed;
    }

    public static GeometryLimits CreateEffectiveLimits(
        GeometryLimits baseLimits,
        int? precisionOverride,
        double? simplifyToleranceOverride,
        bool forceSimplify)
    {
        if (baseLimits == null)
        {
            baseLimits = new GeometryLimits();
        }

        var maxPrecision = baseLimits.MaxCoordinatePrecision;
        if (precisionOverride.HasValue)
        {
            maxPrecision = Math.Clamp(precisionOverride.Value, 0, baseLimits.MaxCoordinatePrecision);
        }

        var simplifyTolerance = simplifyToleranceOverride ?? baseLimits.SimplifyTolerance;
        var maxVertices = baseLimits.MaxVerticesPerGeometry;
        if (simplifyToleranceOverride.HasValue && forceSimplify)
        {
            maxVertices = 0;
        }

        return new GeometryLimits
        {
            MaxVerticesPerGeometry = maxVertices,
            MaxGeometrySize = baseLimits.MaxGeometrySize,
            MaxCoordinatePrecision = maxPrecision,
            SimplifyTolerance = simplifyTolerance
        };
    }

    internal readonly record struct GeoServicesGeometryLimitOptions
    {
        public int? PrecisionOverride { get; init; }
        public double? MaxAllowableOffset { get; init; }
        public int? GeometrySrid { get; init; }
    }

    // GeoServices REST: geometryPrecision rounds X and Y only, and maxAllowableOffset is expressed
    // in the units of the output spatial reference rather than meters.
    public static GeometryLimits CreateGeoServicesEffectiveLimits(
        GeometryLimits baseLimits,
        GeoServicesGeometryLimitOptions options)
    {
        baseLimits ??= new GeometryLimits();

        var maxPrecision = baseLimits.MaxCoordinatePrecision;
        if (options.PrecisionOverride.HasValue)
        {
            maxPrecision = Math.Clamp(options.PrecisionOverride.Value, 0, baseLimits.MaxCoordinatePrecision);
        }

        var hasOutputUnitOffset = options.MaxAllowableOffset is > 0 && double.IsFinite(options.MaxAllowableOffset.Value);
        var simplifyTolerance = options.MaxAllowableOffset ?? baseLimits.SimplifyTolerance;
        var maxVertices = hasOutputUnitOffset ? 0 : baseLimits.MaxVerticesPerGeometry;

        return new RequestGeometryLimits
        {
            GeometrySrid = options.GeometrySrid,
            MaxVerticesPerGeometry = maxVertices,
            MaxGeometrySize = baseLimits.MaxGeometrySize,
            MaxCoordinatePrecision = maxPrecision,
            MaxOverlayCandidatePairs = baseLimits.MaxOverlayCandidatePairs,
            SimplifyTolerance = simplifyTolerance,
            RoundPlanarOnly = true,
            SimplifyToleranceInOutputUnits = hasOutputUnitOffset
        };
    }

    // The same limits for geometries in geometrySrid, used when a geometry was decoded without one.
    public static GeometryLimits ForGeometrySrid(GeometryLimits limits, int? geometrySrid)
    {
        ArgumentNullException.ThrowIfNull(limits);
        var requestLimits = limits as RequestGeometryLimits;
        return new RequestGeometryLimits
        {
            GeometrySrid = geometrySrid,
            MaxVerticesPerGeometry = limits.MaxVerticesPerGeometry,
            MaxGeometrySize = limits.MaxGeometrySize,
            MaxCoordinatePrecision = limits.MaxCoordinatePrecision,
            MaxOverlayCandidatePairs = limits.MaxOverlayCandidatePairs,
            SimplifyTolerance = limits.SimplifyTolerance,
            RoundPlanarOnly = requestLimits?.RoundPlanarOnly ?? false,
            SimplifyToleranceInOutputUnits = requestLimits?.SimplifyToleranceInOutputUnits ?? false,
        };
    }

    public static Geometry ApplyDimensionFilter(Geometry geometry, bool includeZ, bool includeM)
    {
        if (includeZ && includeM)
        {
            return geometry;
        }

        return ApplyDimensionFilterInPlace((Geometry)geometry.Copy(), includeZ, includeM);
    }

    // Same precondition as ApplyLimitsInPlace: the caller decoded the geometry and shares it with no one.
    public static Geometry ApplyDimensionFilterInPlace(Geometry owned, bool includeZ, bool includeM)
    {
        if (includeZ && includeM)
        {
            return owned;
        }

        owned.Apply(new CoordinateDimensionFilter(includeZ, includeM));
        owned.GeometryChanged();
        return owned;
    }

    // TopologyPreservingSimplifier recurses per kept vertex; fall back to iterative simplification
    // for long lines and skip long rings so one geometry cannot overflow the stack.
    private static Geometry SimplifySafely(Geometry geometry, double tolerance)
    {
        if (!ExceedsSequenceVertexLimit(geometry, MaxTopologyPreservingSimplifySequenceVertices))
        {
            return TopologyPreservingSimplifier.Simplify(geometry, tolerance) ?? geometry;
        }

        if (geometry is not (LineString or MultiLineString))
        {
            return geometry;
        }

        try
        {
            var budget = new LineSimplificationBudget(MaxLineSimplifyDistanceChecks, CancellationToken.None);
            return LineSimplification.Simplify(geometry, tolerance, budget);
        }
        catch (LineSimplificationLimitException)
        {
            return geometry;
        }
    }

    private static bool ExceedsSequenceVertexLimit(Geometry root, int maxVertices)
    {
        var pending = new Stack<Geometry>();
        pending.Push(root);
        while (pending.TryPop(out var current))
        {
            switch (current)
            {
                case LineString line when line.NumPoints > maxVertices:
                    return true;
                case Polygon polygon when PolygonExceedsVertexLimit(polygon, maxVertices):
                    return true;
                case GeometryCollection collection:
                    for (var i = 0; i < collection.NumGeometries; i++)
                    {
                        pending.Push(collection.GetGeometryN(i));
                    }

                    break;
            }
        }

        return false;
    }

    private static bool PolygonExceedsVertexLimit(Polygon polygon, int maxVertices)
    {
        if (polygon.ExteriorRing.NumPoints > maxVertices)
        {
            return true;
        }

        for (var i = 0; i < polygon.NumInteriorRings; i++)
        {
            if (polygon.GetInteriorRingN(i).NumPoints > maxVertices)
            {
                return true;
            }
        }

        return false;
    }

    private static double? ResolveSimplifyTolerance(Geometry geometry, GeometryLimits limits)
    {
        if (limits.SimplifyTolerance is not { } simplifyTolerance
            || !double.IsFinite(simplifyTolerance)
            || simplifyTolerance <= 0)
        {
            return null;
        }

        if (limits is RequestGeometryLimits { SimplifyToleranceInOutputUnits: true })
        {
            return simplifyTolerance;
        }

        // OGC WKB carries no SRID, so a geometry decoded from it takes the SRID the request resolved.
        var srid = geometry.SRID > 0 ? geometry.SRID : (limits as RequestGeometryLimits)?.GeometrySrid ?? 0;
        return srid switch
        {
            4326 => ConvertMetersToDegrees(simplifyTolerance, geometry.EnvelopeInternal),
            // Web Mercator (3857) and its aliases already carry metre units; route the alias set
            // through the canonical classifier instead of a local literal list.
            _ when Honua.Core.Features.Shared.Models.SpatialReferenceExtensions.IsWebMercatorSrid(srid)
                => simplifyTolerance,
            _ => null
        };
    }

    private static double ConvertMetersToDegrees(double meters, Envelope envelope)
    {
        var centerLatitude = Math.Clamp(envelope.Centre.Y, -89.9999d, 89.9999d);
        var latitudeRadians = centerLatitude * Math.PI / 180d;
        var metersPerDegreeLatitude = Math.PI * EarthRadiusMeters / 180d;
        var metersPerDegreeLongitude = Math.Max(
            Math.Cos(latitudeRadians) * metersPerDegreeLatitude,
            1d);
        var effectiveMetersPerDegree = Math.Sqrt(metersPerDegreeLatitude * metersPerDegreeLongitude);
        return meters / effectiveMetersPerDegree;
    }

    private class PlanarPrecisionFilter(int decimalPlaces) : IEntireCoordinateSequenceFilter
    {
        public bool Done => false;
        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence sequence)
        {
            // Only the default array sequence exposes its live coordinates here.
            if (sequence.Dimension == 2 && sequence.GetType() == typeof(CoordinateArraySequence))
            {
                foreach (var point in sequence.ToCoordinateArray())
                {
                    point.X = Round(point.X);
                    point.Y = Round(point.Y);
                }

                return;
            }

            for (var i = 0; i < sequence.Count; i++)
            {
                RoundCoordinate(sequence, i);
            }
        }

        protected virtual void RoundCoordinate(CoordinateSequence sequence, int index)
        {
            sequence.SetOrdinate(index, Ordinate.X, Round(sequence.GetOrdinate(index, Ordinate.X)));
            sequence.SetOrdinate(index, Ordinate.Y, Round(sequence.GetOrdinate(index, Ordinate.Y)));
        }

        protected double Round(double value)
            => RoundOrdinate(value, decimalPlaces);
    }

    private sealed class CoordinatePrecisionFilter(int decimalPlaces) : PlanarPrecisionFilter(decimalPlaces)
    {
        protected override void RoundCoordinate(CoordinateSequence sequence, int index)
        {
            base.RoundCoordinate(sequence, index);

            var z = sequence.GetOrdinate(index, Ordinate.Z);
            if (!double.IsNaN(z))
            {
                sequence.SetOrdinate(index, Ordinate.Z, Round(z));
            }

            var m = sequence.GetOrdinate(index, Ordinate.M);
            if (!double.IsNaN(m))
            {
                sequence.SetOrdinate(index, Ordinate.M, Round(m));
            }
        }
    }

    private sealed class CoordinateDimensionFilter(bool includeZ, bool includeM) : ICoordinateSequenceFilter
    {
        private readonly bool _includeZ = includeZ;
        private readonly bool _includeM = includeM;

        public bool Done => false;
        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence sequence, int index)
        {
            if (!_includeZ && sequence.HasZ)
            {
                sequence.SetOrdinate(index, Ordinate.Z, double.NaN);
            }

            if (!_includeM && sequence.HasM)
            {
                sequence.SetOrdinate(index, Ordinate.M, double.NaN);
            }
        }
    }

    // Limits for one request: the configured limits plus the SRID its geometries are in.
    private sealed class RequestGeometryLimits : GeometryLimits
    {
        public int? GeometrySrid { get; init; }
        public bool RoundPlanarOnly { get; init; }
        public bool SimplifyToleranceInOutputUnits { get; init; }
    }
}
