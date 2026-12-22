// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;

namespace Honua.Protocols.GeoServices.GeometryService.Services;

internal readonly record struct LocalMetricOrigin(double X, double Y);

internal readonly record struct LocalMetricScale(double MetersPerX, double MetersPerY);

internal enum LocalMetricMode
{
    Native,
    Geographic,
    WebMercator
}

// How one ground scale is chosen for a geometry that spans latitudes.
internal enum LocalMetricScaling
{
    // The scale at the envelope centre balances the error over both ends of a tall geometry.
    EnvelopeCentre,

    // The largest scale within the envelope never understates a ground distance, so a tolerance
    // stays an upper bound along the whole geometry.
    LargestInEnvelope
}

internal readonly record struct LocalMetricConversion(
    double Value,
    LocalMetricMode Mode,
    double AngularUnitToRadians)
{
    public static LocalMetricConversion Native(double value)
        => new(value, LocalMetricMode.Native, Math.PI / 180d);
}

// Projects a geometry into a local tangent-plane metric space with one scale per axis so
// explicit linear-unit tolerances and distances in generalize/offset match ground meters
// on geographic (meridian convergence) and Web Mercator (sec(lat) conformal scale) CRSs.
internal sealed class GeometryServiceLocalMetricSpace(LocalMetricOrigin origin, LocalMetricScale scale)
{
    private const double MeanEarthRadiusMeters = 6_371_000d;
    private const double Wgs84SemiMajorMeters = 6_378_137d;
    private const double Wgs84Flattening = 1d / 298.257223563d;
    private const double Wgs84EccentricitySquared = (2d * Wgs84Flattening) - (Wgs84Flattening * Wgs84Flattening);
    private const double WebMercatorMaxAbsoluteLatitudeDegrees = 85.0511287798066d;
    private const double MaxGeographicLatitudeRadians = 89.999d * Math.PI / 180d;
    private static readonly double _webMercatorMaxAbsoluteY =
        Wgs84SemiMajorMeters * Math.Log(Math.Tan((Math.PI / 4d) + (WebMercatorMaxAbsoluteLatitudeDegrees * Math.PI / 360d)));

    public static LocalMetricConversion ResolveLinearParameter(
        double valueInUnit,
        string unitName,
        (int Srid, bool IsGeographic, double MetersPerNativeUnit) crs)
    {
        var valueMeters = valueInUnit * GeometryServiceRequestParser.GetUnitMultiplier(unitName);
        if (!double.IsFinite(valueMeters))
        {
            return LocalMetricConversion.Native(double.NaN);
        }

        if (crs.IsGeographic)
        {
            return new LocalMetricConversion(valueMeters, LocalMetricMode.Geographic, crs.MetersPerNativeUnit / MeanEarthRadiusMeters);
        }

        if (SpatialReferenceExtensions.IsWebMercatorSrid(crs.Srid))
        {
            return new LocalMetricConversion(valueMeters, LocalMetricMode.WebMercator, Math.PI / 180d);
        }

        return LocalMetricConversion.Native(valueMeters / crs.MetersPerNativeUnit);
    }

    // Each line of a multipart line is measured in its own space, so distant parts do not affect it.
    public static Geometry Transform(
        Geometry geometry,
        (LocalMetricConversion Conversion, LocalMetricScaling Scaling) metric,
        Func<Geometry, Geometry> transform)
    {
        if (metric.Conversion.Mode == LocalMetricMode.Native || geometry is not MultiLineString || geometry.NumGeometries <= 1)
        {
            return TransformPart(geometry, metric, transform);
        }

        var lines = Enumerable.Range(0, geometry.NumGeometries)
            .Select(i => TransformPart(geometry.GetGeometryN(i), metric, transform))
            .SelectMany(static part => LineStringExtracter.GetLines(part).OfType<LineString>())
            .Where(static line => !line.IsEmpty)
            .ToArray();

        return lines.Length switch
        {
            0 => geometry.Factory.CreateEmpty(Dimension.Curve),
            1 => lines[0],
            _ => geometry.Factory.CreateMultiLineString(lines)
        };
    }

    private static Geometry TransformPart(
        Geometry geometry,
        (LocalMetricConversion Conversion, LocalMetricScaling Scaling) metric,
        Func<Geometry, Geometry> transform)
    {
        var space = metric.Conversion.Mode switch
        {
            LocalMetricMode.Geographic => CreateForGeographic(geometry, metric.Conversion.AngularUnitToRadians, metric.Scaling),
            LocalMetricMode.WebMercator => CreateForWebMercator(geometry, metric.Scaling),
            _ => null
        };
        return space is null
            ? transform(geometry)
            : space.FromMetricCopy(transform(space.ToMetricCopy(geometry)));
    }

    private static GeometryServiceLocalMetricSpace? CreateForGeographic(
        Geometry geometry,
        double angularUnitToRadians,
        LocalMetricScaling scaling)
    {
        var origin = ReadOrigin(geometry, scaling);
        if (origin is null)
        {
            return null;
        }

        var unitRadians = double.IsFinite(angularUnitToRadians) && angularUnitToRadians > 0d
            ? angularUnitToRadians
            : Math.PI / 180d;
        // A degree of longitude is longest nearest the equator, a degree of latitude nearest the pole.
        var envelope = geometry.EnvelopeInternal;
        var latitudeForNorthScale = scaling == LocalMetricScaling.LargestInEnvelope
            ? Math.Max(Math.Abs(envelope.MinY), Math.Abs(envelope.MaxY))
            : origin.Value.Y;
        var eastPhi = ToGeographicRadians(origin.Value.Y, unitRadians);
        var primeVerticalRadius = Wgs84SemiMajorMeters / EllipsoidalLatitudeFactor(eastPhi);
        var meridionalRadius = Wgs84SemiMajorMeters * (1d - Wgs84EccentricitySquared)
            / Math.Pow(EllipsoidalLatitudeFactor(ToGeographicRadians(latitudeForNorthScale, unitRadians)), 3);
        return new GeometryServiceLocalMetricSpace(
            origin.Value,
            new LocalMetricScale(primeVerticalRadius * Math.Cos(eastPhi) * unitRadians, meridionalRadius * unitRadians));
    }

    private static double ToGeographicRadians(double latitude, double unitRadians)
        => Math.Clamp(latitude * unitRadians, -MaxGeographicLatitudeRadians, MaxGeographicLatitudeRadians);

    private static double EllipsoidalLatitudeFactor(double phi)
    {
        var sinPhi = Math.Sin(phi);
        return Math.Sqrt(1d - (Wgs84EccentricitySquared * sinPhi * sinPhi));
    }

    private static GeometryServiceLocalMetricSpace? CreateForWebMercator(Geometry geometry, LocalMetricScaling scaling)
    {
        var origin = ReadOrigin(geometry, scaling);
        if (origin is null)
        {
            return null;
        }

        // Web Mercator local conformal scale factor is sec(lat) = cosh(y / R),
        // so ground meters per Mercator unit is 1 / cosh(y / R).
        var clampedY = Math.Clamp(origin.Value.Y, -_webMercatorMaxAbsoluteY, _webMercatorMaxAbsoluteY);
        var metersPerMercatorUnit = 1d / Math.Cosh(clampedY / Wgs84SemiMajorMeters);
        return new GeometryServiceLocalMetricSpace(origin.Value, new LocalMetricScale(metersPerMercatorUnit, metersPerMercatorUnit));
    }

    private Geometry ToMetricCopy(Geometry geometry)
    {
        var copy = geometry.Copy();
        copy.Apply(new ForwardScaleFilter(origin, scale));
        copy.GeometryChanged();
        return copy;
    }

    private Geometry FromMetricCopy(Geometry metricGeometry)
    {
        if (metricGeometry.IsEmpty)
        {
            return metricGeometry;
        }

        var copy = metricGeometry.Copy();
        copy.Apply(new InverseScaleFilter(origin, scale));
        copy.GeometryChanged();
        return copy;
    }

    private static LocalMetricOrigin? ReadOrigin(Geometry geometry, LocalMetricScaling scaling)
    {
        var envelope = geometry.EnvelopeInternal;
        if (geometry.IsEmpty || envelope.IsNull)
        {
            return null;
        }

        var originX = envelope.Centre.X;
        var originY = scaling == LocalMetricScaling.LargestInEnvelope
            ? Math.Max(envelope.MinY, Math.Min(0d, envelope.MaxY))
            : envelope.Centre.Y;
        if (!double.IsFinite(originX) || !double.IsFinite(originY))
        {
            throw new ArgumentException("Geometry coordinates must be finite.");
        }

        return new LocalMetricOrigin(originX, originY);
    }

    private sealed class ForwardScaleFilter(LocalMetricOrigin origin, LocalMetricScale scale) : ICoordinateSequenceFilter
    {
        public bool Done => false;
        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence seq, int i)
        {
            var x = seq.GetX(i);
            var y = seq.GetY(i);
            EnsureFinite(x, y, "Geometry coordinates must be finite.");
            var scaledX = (x - origin.X) * scale.MetersPerX;
            var scaledY = (y - origin.Y) * scale.MetersPerY;
            EnsureFinite(scaledX, scaledY, "Geometry coordinates overflow during metric conversion.");
            seq.SetX(i, scaledX);
            seq.SetY(i, scaledY);
        }
    }

    private sealed class InverseScaleFilter(LocalMetricOrigin origin, LocalMetricScale scale) : ICoordinateSequenceFilter
    {
        public bool Done => false;
        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence seq, int i)
        {
            var x = seq.GetX(i);
            var y = seq.GetY(i);
            EnsureFinite(x, y, "Geometry coordinates must be finite.");
            var scaledX = origin.X + (x / scale.MetersPerX);
            var scaledY = origin.Y + (y / scale.MetersPerY);
            EnsureFinite(scaledX, scaledY, "Geometry coordinates overflow during metric conversion.");
            seq.SetX(i, scaledX);
            seq.SetY(i, scaledY);
        }
    }

    private static void EnsureFinite(double x, double y, string message)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            throw new ArgumentException(message);
        }
    }
}
