// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;

namespace Honua.Protocols.GeoServices.GeometryService.Services;

// Projects a geometry into a local tangent-plane metric space centered on its envelope so
// explicit linear-unit tolerances and distances in generalize/offset match ground meters
// on geographic (meridian convergence) and Web Mercator (sec(lat) conformal scale) CRSs.
internal readonly record struct GeometryServiceLocalMetricSpace(
    double OriginX,
    double OriginY,
    double MetersPerX,
    double MetersPerY)
{
    private const double Wgs84SemiMajorMeters = 6_378_137d;
    private const double Wgs84Flattening = 1d / 298.257223563d;
    private const double Wgs84EccentricitySquared = (2d * Wgs84Flattening) - (Wgs84Flattening * Wgs84Flattening);
    private const double WebMercatorMaxAbsoluteLatitudeDegrees = 85.0511287798066d;
    private const double MaxGeographicLatitudeRadians = 89.999d * Math.PI / 180d;
    private static readonly double _webMercatorMaxAbsoluteY =
        Wgs84SemiMajorMeters * Math.Log(Math.Tan((Math.PI / 4d) + (WebMercatorMaxAbsoluteLatitudeDegrees * Math.PI / 360d)));

    public static bool TryCreate(
        Geometry geometry,
        bool isGeographic,
        double angularUnitToRadians,
        out GeometryServiceLocalMetricSpace space)
    {
        var envelope = geometry.EnvelopeInternal;
        if (geometry.IsEmpty || envelope.IsNull)
        {
            space = default;
            return false;
        }

        var originX = envelope.Centre.X;
        var originY = envelope.Centre.Y;
        if (!double.IsFinite(originX) || !double.IsFinite(originY))
        {
            throw new ArgumentException("Geometry coordinates must be finite.");
        }

        if (isGeographic)
        {
            var unitRadians = double.IsFinite(angularUnitToRadians) && angularUnitToRadians > 0d
                ? angularUnitToRadians
                : Math.PI / 180d;
            var phi = Math.Clamp(originY * unitRadians, -MaxGeographicLatitudeRadians, MaxGeographicLatitudeRadians);
            var sinPhi = Math.Sin(phi);
            var cosPhi = Math.Cos(phi);
            var w = Math.Sqrt(1d - (Wgs84EccentricitySquared * sinPhi * sinPhi));
            var primeVerticalRadius = Wgs84SemiMajorMeters / w;
            var meridionalRadius = Wgs84SemiMajorMeters * (1d - Wgs84EccentricitySquared) / (w * w * w);
            space = new GeometryServiceLocalMetricSpace(
                originX,
                originY,
                primeVerticalRadius * cosPhi * unitRadians,
                meridionalRadius * unitRadians);
            return true;
        }

        // Web Mercator local conformal scale factor is sec(lat) = cosh(y / R),
        // so ground meters per Mercator unit is 1 / cosh(y / R).
        var clampedY = Math.Clamp(originY, -_webMercatorMaxAbsoluteY, _webMercatorMaxAbsoluteY);
        var metersPerMercatorUnit = 1d / Math.Cosh(clampedY / Wgs84SemiMajorMeters);
        space = new GeometryServiceLocalMetricSpace(originX, originY, metersPerMercatorUnit, metersPerMercatorUnit);
        return true;
    }

    public Geometry ToMetricCopy(Geometry geometry)
    {
        var copy = geometry.Copy();
        copy.Apply(new ScaleFilter(OriginX, OriginY, MetersPerX, MetersPerY, forward: true));
        copy.GeometryChanged();
        return copy;
    }

    public Geometry FromMetricCopy(Geometry metricGeometry)
    {
        if (metricGeometry.IsEmpty)
        {
            return metricGeometry;
        }

        var copy = metricGeometry.Copy();
        copy.Apply(new ScaleFilter(OriginX, OriginY, MetersPerX, MetersPerY, forward: false));
        copy.GeometryChanged();
        return copy;
    }

    private sealed class ScaleFilter(
        double originX,
        double originY,
        double metersPerX,
        double metersPerY,
        bool forward) : ICoordinateSequenceFilter
    {
        public bool Done => false;
        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence seq, int i)
        {
            var x = seq.GetX(i);
            var y = seq.GetY(i);
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                throw new ArgumentException("Geometry coordinates must be finite.");
            }

            var scaledX = forward ? (x - originX) * metersPerX : originX + (x / metersPerX);
            var scaledY = forward ? (y - originY) * metersPerY : originY + (y / metersPerY);
            if (!double.IsFinite(scaledX) || !double.IsFinite(scaledY))
            {
                throw new ArgumentException("Geometry coordinates overflow during metric conversion.");
            }

            seq.SetX(i, scaledX);
            seq.SetY(i, scaledY);
        }
    }
}
