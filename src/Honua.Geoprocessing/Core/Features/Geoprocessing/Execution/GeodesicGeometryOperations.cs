// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Union;

namespace Honua.Geoprocessing.Execution;

internal static class GeodesicGeometryOperations
{
    // Just below half the WGS 84 meridional circumference (~20,003.9 km); larger buffers wrap past the antipode.
    internal const double MaxGeodesicBufferMeters = 20_000_000.0;

    private const double Wgs84SemiMajorMeters = 6_378_137.0;
    private const double Wgs84Flattening = 1.0 / 298.257223563;
    private const double Wgs84SemiMinorMeters = Wgs84SemiMajorMeters * (1.0 - Wgs84Flattening);
    private const double Wgs84EccentricitySquared = (2.0 * Wgs84Flattening) - (Wgs84Flattening * Wgs84Flattening);
    private static readonly double Wgs84Eccentricity = Math.Sqrt(Wgs84EccentricitySquared);
    private const double Wgs84MeanRadiusMeters = 6_371_008.7714;
    internal const double DegreesToRadians = Math.PI / 180.0;
    private const double RadiansToDegrees = 180.0 / Math.PI;
    private const int MaxVincentyIterations = 200;
    private const double VincentyTolerance = 1e-12;
    private const int MaxWrapBands = 16;

    // About 0.1 m at the equator: reprojected world extents rarely land on exactly +/-180.
    private const double FullCircleToleranceDegrees = 1e-6;

    private static readonly double[] GaussNodes =
    [
        -0.8611363115940526,
        -0.3399810435848563,
        0.3399810435848563,
        0.8611363115940526
    ];

    private static readonly double[] GaussWeights =
    [
        0.3478548451374538,
        0.6521451548625461,
        0.6521451548625461,
        0.3478548451374538
    ];

    internal static bool IsGeographicSrid(int srid) => GeographicSridClassifier.IsGeographicSrid(srid);

    internal static double ComputeEllipsoidalDistanceMeters(
        double lat1Deg,
        double lon1Deg,
        double lat2Deg,
        double lon2Deg)
    {
        if (!double.IsFinite(lat1Deg) || !double.IsFinite(lon1Deg)
            || !double.IsFinite(lat2Deg) || !double.IsFinite(lon2Deg))
        {
            return double.NaN;
        }

        var phi1 = lat1Deg * DegreesToRadians;
        var phi2 = lat2Deg * DegreesToRadians;
        var deltaLon = NormalizeLongitudeRadians((lon2Deg - lon1Deg) * DegreesToRadians);

        if (Math.Abs(phi1 - phi2) < 1e-15 && Math.Abs(deltaLon) < 1e-15)
        {
            return 0.0;
        }

        var u1 = Math.Atan((1.0 - Wgs84Flattening) * Math.Tan(phi1));
        var u2 = Math.Atan((1.0 - Wgs84Flattening) * Math.Tan(phi2));
        var sinU1 = Math.Sin(u1);
        var cosU1 = Math.Cos(u1);
        var sinU2 = Math.Sin(u2);
        var cosU2 = Math.Cos(u2);

        var lambda = deltaLon;
        double sinSigma = 0;
        double cosSigma = 0;
        double sigma = 0;
        double cosSqAlpha = 0;
        double cos2SigmaM = 0;

        var converged = false;
        for (var iteration = 0; iteration < MaxVincentyIterations; iteration++)
        {
            var sinLambda = Math.Sin(lambda);
            var cosLambda = Math.Cos(lambda);
            var term1 = cosU2 * sinLambda;
            var term2 = cosU1 * sinU2 - sinU1 * cosU2 * cosLambda;
            sinSigma = Math.Sqrt(term1 * term1 + term2 * term2);
            if (sinSigma == 0.0)
            {
                return 0.0;
            }

            cosSigma = sinU1 * sinU2 + cosU1 * cosU2 * cosLambda;
            sigma = Math.Atan2(sinSigma, cosSigma);
            var sinAlpha = cosU1 * cosU2 * sinLambda / sinSigma;
            cosSqAlpha = 1.0 - sinAlpha * sinAlpha;
            cos2SigmaM = cosSqAlpha == 0.0
                ? 0.0
                : cosSigma - 2.0 * sinU1 * sinU2 / cosSqAlpha;

            var c = Wgs84Flattening / 16.0 * cosSqAlpha * (4.0 + Wgs84Flattening * (4.0 - 3.0 * cosSqAlpha));
            var previousLambda = lambda;
            lambda = deltaLon + (1.0 - c) * Wgs84Flattening * sinAlpha
                * (sigma + c * sinSigma * (cos2SigmaM + c * cosSigma * (-1.0 + 2.0 * cos2SigmaM * cos2SigmaM)));

            if (Math.Abs(lambda - previousLambda) < VincentyTolerance)
            {
                converged = true;
                break;
            }
        }

        if (!converged)
        {
            // Vincenty does not converge for near-antipodal pairs; fall back to spherical Haversine.
            return ComputeHaversineDistanceMeters(lat1Deg, lon1Deg, lat2Deg, lon2Deg);
        }

        var uSq = cosSqAlpha * (Wgs84SemiMajorMeters * Wgs84SemiMajorMeters - Wgs84SemiMinorMeters * Wgs84SemiMinorMeters)
            / (Wgs84SemiMinorMeters * Wgs84SemiMinorMeters);
        var aCoeff = 1.0 + uSq / 16384.0 * (4096.0 + uSq * (-768.0 + uSq * (320.0 - 175.0 * uSq)));
        var bCoeff = uSq / 1024.0 * (256.0 + uSq * (-128.0 + uSq * (74.0 - 47.0 * uSq)));
        var deltaSigma = bCoeff * sinSigma
            * (cos2SigmaM + bCoeff / 4.0
                * (cosSigma * (-1.0 + 2.0 * cos2SigmaM * cos2SigmaM)
                    - bCoeff / 6.0 * cos2SigmaM * (-3.0 + 4.0 * sinSigma * sinSigma)
                        * (-3.0 + 4.0 * cos2SigmaM * cos2SigmaM)));

        return Wgs84SemiMinorMeters * aCoeff * (sigma - deltaSigma);
    }

    internal static double ComputeHaversineDistanceMeters(
        double lat1Deg,
        double lon1Deg,
        double lat2Deg,
        double lon2Deg)
    {
        var phi1 = lat1Deg * DegreesToRadians;
        var phi2 = lat2Deg * DegreesToRadians;
        var dPhi = (lat2Deg - lat1Deg) * DegreesToRadians;
        var dLambda = NormalizeLongitudeRadians((lon2Deg - lon1Deg) * DegreesToRadians);

        var sinHalfPhi = Math.Sin(dPhi * 0.5);
        var sinHalfLambda = Math.Sin(dLambda * 0.5);
        var h = sinHalfPhi * sinHalfPhi + Math.Cos(phi1) * Math.Cos(phi2) * sinHalfLambda * sinHalfLambda;
        h = Math.Clamp(h, 0.0, 1.0);
        return 2.0 * Wgs84MeanRadiusMeters * Math.Asin(Math.Sqrt(h));
    }

    internal static double ComputeGeodesicLengthMeters(Geometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        if (geometry.IsEmpty)
        {
            return 0.0;
        }

        return geometry switch
        {
            LineString line => ComputeCoordinateSequenceLengthMeters(line.CoordinateSequence),
            Polygon polygon => ComputePolygonPerimeterMeters(polygon),
            GeometryCollection collection => SumCollection(collection, ComputeGeodesicLengthMeters),
            _ => 0.0,
        };
    }

    internal static double ComputeGeodesicAreaSquareMeters(Geometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        if (geometry.IsEmpty)
        {
            return 0.0;
        }

        return geometry switch
        {
            Polygon polygon => ComputePolygonAreaSquareMeters(polygon),
            GeometryCollection collection => SumCollection(collection, ComputeGeodesicAreaSquareMeters),
            _ => 0.0,
        };
    }

    internal static Geometry BufferGeodesic(Geometry geometry, double distanceMeters, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        if (!double.IsFinite(distanceMeters) || distanceMeters <= 0d || distanceMeters > MaxGeodesicBufferMeters)
        {
            throw new ArgumentOutOfRangeException(
                nameof(distanceMeters),
                $"Geodesic buffer distance must be positive, finite, and at most {MaxGeodesicBufferMeters} meters.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var originLon = ComputeOriginLongitude(geometry, geometry.Centroid);
        var continuous = geometry.Copy();
        continuous.Apply(new CoordinateTransformFilter((lon, lat) =>
            (originLon + WrapLongitudeDeltaDegrees(lon - originLon), lat)));

        var bufferedGeo = UnionParts(LatitudeBands.Split(continuous).ConvertAll(band =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return BufferInLocalPlane(band, distanceMeters, cancellationToken);
        }));
        var wrapped = SplitAtAntimeridian(bufferedGeo, cancellationToken);
        wrapped.SRID = geometry.SRID;
        return wrapped;
    }

    private static Geometry UnionParts(List<Geometry> parts)
        => parts.Count == 1 ? parts[0] : UnaryUnionOp.Union(parts);

    private static Geometry BufferInLocalPlane(Geometry geometry, double distanceMeters, CancellationToken cancellationToken)
    {
        var centroid = geometry.Centroid;
        var originLon = centroid.IsEmpty ? 0.0 : centroid.X;
        var originLat = centroid.IsEmpty ? 0.0 : Math.Clamp(centroid.Y, -89.9, 89.9);
        var cosOriginLat = Math.Max(1e-6, Math.Cos(originLat * DegreesToRadians));
        var metersPerDegLat = 111_132.92 - 559.82 * Math.Cos(2.0 * originLat * DegreesToRadians)
            + 1.175 * Math.Cos(4.0 * originLat * DegreesToRadians);
        var metersPerDegLon = 111_412.84 * cosOriginLat - 93.5 * Math.Cos(3.0 * originLat * DegreesToRadians);

        var halfLonDegrees = distanceMeters / metersPerDegLon;
        var halfLatDegrees = distanceMeters / metersPerDegLat;
        if (distanceMeters < MaxGeodesicBufferMeters
            && halfLonDegrees >= 180.0
            && TryCreatePolarCapBuffer(geometry, originLat, halfLatDegrees) is { } polarCap)
        {
            return polarCap;
        }

        var local = geometry.Copy();
        local.Apply(new CoordinateTransformFilter((lon, lat) =>
            ((lon - originLon) * metersPerDegLon, (lat - originLat) * metersPerDegLat)));

        var buffered = GeometryBufferJobExecutor.BufferCooperatively(local, distanceMeters, cancellationToken).Copy();
        buffered.Apply(new CoordinateTransformFilter((x, y) =>
            (originLon + x / metersPerDegLon, Math.Clamp(originLat + y / metersPerDegLat, -90.0, 90.0))));
        return buffered;
    }

    private static Geometry? TryCreatePolarCapBuffer(Geometry geometry, double originLat, double halfLatDegrees)
    {
        var envelope = geometry.EnvelopeInternal;
        if (envelope.IsNull)
        {
            return null;
        }

        if (originLat > 0.0 && envelope.MaxY + halfLatDegrees >= 90.0)
        {
            return geometry.Factory.ToGeometry(
                new Envelope(-180.0, 180.0, Math.Max(-90.0, envelope.MinY - halfLatDegrees), 90.0));
        }

        if (originLat < 0.0 && envelope.MinY - halfLatDegrees <= -90.0)
        {
            return geometry.Factory.ToGeometry(
                new Envelope(-180.0, 180.0, -90.0, Math.Min(90.0, envelope.MaxY + halfLatDegrees)));
        }

        return null;
    }

    // Circular mean longitude keeps geometries whose segments cross the antimeridian centred near
    // +/-180 degrees instead of snapping the local tangent origin to 0 degrees.
    private static double ComputeOriginLongitude(Geometry geometry, Point centroid)
    {
        var sumSin = 0.0;
        var sumCos = 0.0;
        foreach (var coordinate in geometry.Coordinates)
        {
            if (!double.IsFinite(coordinate.X))
            {
                continue;
            }

            var radians = coordinate.X * DegreesToRadians;
            sumSin += Math.Sin(radians);
            sumCos += Math.Cos(radians);
        }

        if (Math.Abs(sumSin) > 1e-12 || Math.Abs(sumCos) > 1e-12)
        {
            return Math.Atan2(sumSin, sumCos) * RadiansToDegrees;
        }

        return centroid.IsEmpty ? 0.0 : centroid.X;
    }

    // Longitudes stay continuous through the inverse projection; the ring is then cut at every
    // multiple of 180 degrees east or west and each piece is shifted back into -180..180, so a buffer
    // that crosses the antimeridian becomes a MultiPolygon instead of a ring spanning the globe.
    internal static Geometry SplitAtAntimeridian(Geometry continuous, CancellationToken cancellationToken)
    {
        var envelope = continuous.EnvelopeInternal;
        if (ResolveWrapBandRange(envelope) is not var (firstWorld, lastWorld))
        {
            return continuous;
        }

        var factory = continuous.Factory;
        var pieces = new List<Geometry>();
        for (var world = firstWorld; world <= lastWorld; world++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var offset = world * 360.0;
            var window = factory.ToGeometry(new Envelope(offset - 180.0, offset + 180.0, -90.0, 90.0));
            var piece = continuous.Intersection(window);
            if (piece.IsEmpty)
            {
                continue;
            }

            piece.Apply(new CoordinateTransformFilter((lon, lat) => (lon - offset, lat)));
            pieces.Add(piece);
        }

        return pieces.Count == 1 ? pieces[0] : factory.BuildGeometry(pieces).Union();
    }

    private static (int FirstWorld, int LastWorld)? ResolveWrapBandRange(Envelope envelope)
    {
        if (envelope.IsNull)
        {
            return null;
        }

        if (!double.IsFinite(envelope.MinX) || !double.IsFinite(envelope.MaxX))
        {
            throw new ArgumentOutOfRangeException(
                nameof(envelope),
                "Antimeridian wrap range requires finite longitude bounds.");
        }

        if (envelope.MinX >= -180.0 && envelope.MaxX <= 180.0)
        {
            return null;
        }

        var firstWorld = Math.Floor((envelope.MinX + 180.0) / 360.0);
        var lastWorld = Math.Floor((envelope.MaxX + 180.0) / 360.0);
        if (!double.IsFinite(firstWorld)
            || !double.IsFinite(lastWorld)
            || firstWorld < int.MinValue
            || lastWorld > int.MaxValue
            || firstWorld > lastWorld
            || lastWorld - firstWorld > MaxWrapBands)
        {
            throw new ArgumentOutOfRangeException(
                nameof(envelope),
                $"Antimeridian wrap range exceeds the maximum supported {MaxWrapBands} world bands.");
        }

        return ((int)firstWorld, (int)lastWorld);
    }

    internal static bool TryNormalizeLinearUnit(string? unit, out string normalized, out double metersPerUnit)
    {
        if (string.IsNullOrWhiteSpace(unit))
        {
            normalized = "meters";
            metersPerUnit = 1.0;
            return true;
        }

        switch (unit.Trim().ToLowerInvariant())
        {
            case "m" or "meter" or "meters" or "metre" or "metres":
                normalized = "meters";
                metersPerUnit = 1.0;
                return true;
            case "km" or "kilometer" or "kilometers" or "kilometre" or "kilometres":
                normalized = "kilometers";
                metersPerUnit = 1_000.0;
                return true;
            case "ft" or "foot" or "feet":
                normalized = "feet";
                metersPerUnit = 0.3048;
                return true;
            case "yd" or "yard" or "yards":
                normalized = "yards";
                metersPerUnit = 0.9144;
                return true;
            case "mi" or "mile" or "miles":
                normalized = "miles";
                metersPerUnit = 1_609.344;
                return true;
            case "nmi" or "nautical-mile" or "nautical-miles" or "nautical_miles":
                normalized = "nautical-miles";
                metersPerUnit = 1_852.0;
                return true;
            default:
                normalized = "";
                metersPerUnit = 0.0;
                return false;
        }
    }

    internal static bool TryNormalizeAreaUnit(string? unit, out string normalized, out double squareMetersPerUnit)
    {
        if (string.IsNullOrWhiteSpace(unit))
        {
            normalized = "square-meters";
            squareMetersPerUnit = 1.0;
            return true;
        }

        switch (unit.Trim().ToLowerInvariant())
        {
            case "m2" or "sqm" or "square-meter" or "square-meters" or "square_meters" or "square-metre" or "square-metres":
                normalized = "square-meters";
                squareMetersPerUnit = 1.0;
                return true;
            case "km2" or "sqkm" or "square-kilometer" or "square-kilometers" or "square_kilometers":
                normalized = "square-kilometers";
                squareMetersPerUnit = 1_000_000.0;
                return true;
            case "ha" or "hectare" or "hectares":
                normalized = "hectares";
                squareMetersPerUnit = 10_000.0;
                return true;
            case "ac" or "acre" or "acres":
                normalized = "acres";
                squareMetersPerUnit = 4_046.8564224;
                return true;
            case "ft2" or "sqft" or "square-foot" or "square-feet" or "square_feet":
                normalized = "square-feet";
                squareMetersPerUnit = 0.09290304;
                return true;
            case "mi2" or "sqmi" or "square-mile" or "square-miles" or "square_miles":
                normalized = "square-miles";
                squareMetersPerUnit = 2_589_988.110336;
                return true;
            default:
                normalized = "";
                squareMetersPerUnit = 0.0;
                return false;
        }
    }

    private static double ComputePolygonPerimeterMeters(Polygon polygon)
    {
        var total = ComputeCoordinateSequenceLengthMeters(polygon.ExteriorRing.CoordinateSequence);
        for (var i = 0; i < polygon.NumInteriorRings; i++)
        {
            total += ComputeCoordinateSequenceLengthMeters(polygon.GetInteriorRingN(i).CoordinateSequence);
        }

        return total;
    }

    private static double ComputeCoordinateSequenceLengthMeters(CoordinateSequence sequence)
    {
        if (sequence.Count < 2)
        {
            return 0.0;
        }

        var total = 0.0;
        for (var i = 1; i < sequence.Count; i++)
        {
            total += ComputeEllipsoidalDistanceMeters(
                sequence.GetY(i - 1),
                sequence.GetX(i - 1),
                sequence.GetY(i),
                sequence.GetX(i));
        }

        return total;
    }

    private static double ComputePolygonAreaSquareMeters(Polygon polygon)
    {
        var area = ComputeRingAreaSquareMeters(polygon.ExteriorRing.CoordinateSequence);
        for (var i = 0; i < polygon.NumInteriorRings; i++)
        {
            area -= ComputeRingAreaSquareMeters(polygon.GetInteriorRingN(i).CoordinateSequence);
        }

        return Math.Max(0.0, area);
    }

    private static double ComputeRingAreaSquareMeters(CoordinateSequence ring)
    {
        if (ring.Count < 4)
        {
            return 0.0;
        }

        if (IsWorldWideMapRing(ring))
        {
            return Math.Abs(IntegrateRingSignedArea(ring, static delta => delta));
        }

        // Edges run the short way around the globe, as they do for length and buffer, so a ring that
        // crosses the antimeridian keeps its true width.
        var signedArea = IntegrateRingSignedArea(ring, WrapLongitudeDeltaDegrees);
        return Math.Abs(CountPoleWindings(ring)) switch
        {
            0 => Math.Abs(signedArea),
            1 => ResolvePolarAreaSquareMeters(signedArea),
            _ => throw new ArgumentOutOfRangeException(
                nameof(ring),
                "Geodesic area does not support rings that wrap a pole more than once.")
        };
    }

    private static int CountPoleWindings(CoordinateSequence ring)
    {
        var eastDegrees = Enumerable.Range(0, ring.Count - 1)
            .Sum(edge => WrapLongitudeDeltaDegrees(ring.GetX(edge + 1) - ring.GetX(edge)));
        return double.IsFinite(eastDegrees) ? (int)Math.Round(eastDegrees / 360.0) : 0;
    }

    // Whether the ring is laid out from one side of the world map to the other, so its longitudes must not
    // wrap. Read that way, a ring that only crosses the antimeridian intersects itself or has another edge
    // longer than half the globe, which runs the short way.
    private static bool IsWorldWideMapRing(CoordinateSequence ring)
    {
        var hasWorldEdge = false;
        for (var edge = 0; edge < ring.Count - 1; edge++)
        {
            if (IsWorldEdge(ring, edge))
            {
                hasWorldEdge = true;
            }
            else if (Math.Abs(ring.GetX(edge + 1) - ring.GetX(edge)) > 180.0 + FullCircleToleranceDegrees)
            {
                return false;
            }
        }

        return hasWorldEdge && new LinearRing(ring, GeometryFactory.Default).IsSimple;
    }

    // An edge from -180 to 180 is the top or bottom of the map when the ring turns up or down the side of
    // the map next to it. Otherwise it only steps over the antimeridian and has no length.
    private static bool IsWorldEdge(CoordinateSequence ring, int edge)
    {
        var edgeCount = ring.Count - 1;
        return Math.Abs(Math.Abs(ring.GetX(edge + 1) - ring.GetX(edge)) - 360.0) <= FullCircleToleranceDegrees
            && (RunsAlongMeridian(ring, (edge + 1) % edgeCount)
                || RunsAlongMeridian(ring, (edge + edgeCount - 1) % edgeCount));
    }

    private static bool RunsAlongMeridian(CoordinateSequence ring, int edge)
        => Math.Abs(ring.GetX(edge + 1) - ring.GetX(edge)) <= FullCircleToleranceDegrees
            && Math.Abs(ring.GetY(edge + 1) - ring.GetY(edge)) > FullCircleToleranceDegrees;

    private static double IntegrateRingSignedArea(CoordinateSequence ring, Func<double, double> resolveDeltaDegrees)
    {
        var signedArea = 0.0;
        for (var i = 0; i < ring.Count - 1; i++)
        {
            var lat1 = Math.Clamp(ring.GetY(i), -90.0, 90.0) * DegreesToRadians;
            var lat2 = Math.Clamp(ring.GetY(i + 1), -90.0, 90.0) * DegreesToRadians;
            var dLon = resolveDeltaDegrees(ring.GetX(i + 1) - ring.GetX(i)) * DegreesToRadians;
            if (!double.IsFinite(dLon) || Math.Abs(dLon) < 1e-18)
            {
                continue;
            }

            var midLat = 0.5 * (lat1 + lat2);
            var halfDLat = 0.5 * (lat2 - lat1);
            var segmentIntegral = 0.0;
            for (var q = 0; q < GaussNodes.Length; q++)
            {
                segmentIntegral += GaussWeights[q] * EllipsoidalAreaLatitudePrimitive(midLat + (halfDLat * GaussNodes[q]));
            }

            signedArea += 0.5 * dLon * segmentIntegral;
        }

        return signedArea;
    }

    // The integral measures from the equator; around a pole the ring encloses the rest of the hemisphere.
    private static double ResolvePolarAreaSquareMeters(double signedArea)
    {
        var hemisphereArea = 2.0 * Math.PI * EllipsoidalAreaLatitudePrimitive(0.5 * Math.PI);
        var totalArea = 2.0 * hemisphereArea;
        var polarArea = (hemisphereArea - signedArea) % totalArea;
        if (polarArea < 0.0)
        {
            polarArea += totalArea;
        }

        return Math.Min(polarArea, totalArea - polarArea);
    }

    private static double EllipsoidalAreaLatitudePrimitive(double latRad)
    {
        var sinLat = Math.Sin(latRad);
        var eSin = Wgs84Eccentricity * sinLat;
        var oneMinusESinSq = 1.0 - (eSin * eSin);

        var term1 = sinLat / oneMinusESinSq;
        var term2 = (0.5 / Wgs84Eccentricity) * Math.Log((1.0 + eSin) / (1.0 - eSin));
        return 0.5 * Wgs84SemiMajorMeters * Wgs84SemiMajorMeters * (1.0 - Wgs84EccentricitySquared) * (term1 + term2);
    }

    private static double SumCollection(GeometryCollection collection, Func<Geometry, double> measure)
    {
        var total = 0.0;
        for (var i = 0; i < collection.NumGeometries; i++)
        {
            total += measure(collection.GetGeometryN(i));
        }

        return total;
    }

    private static double NormalizeLongitudeRadians(double radians)
        => double.IsFinite(radians) ? Math.IEEERemainder(radians, 2.0 * Math.PI) : radians;

    private static double WrapLongitudeDeltaDegrees(double delta)
        => double.IsFinite(delta) ? Math.IEEERemainder(delta, 360.0) : delta;

    private sealed class CoordinateTransformFilter(Func<double, double, (double X, double Y)> transform)
        : ICoordinateSequenceFilter
    {
        public bool Done => false;

        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence seq, int i)
        {
            var (x, y) = transform(seq.GetX(i), seq.GetY(i));
            seq.SetX(i, x);
            seq.SetY(i, y);
        }
    }
}
