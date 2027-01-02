// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Infrastructure.Validation;

// An edge longer than half the world can be read the long way or as the shorter path across the
// antimeridian, so the person editing has to say which one they mean.
internal static class LongitudeSpanValidator
{
    private const double MaxSpanDegrees = 180d;

    // Web Mercator coordinates carry rounding error, so an edge of exactly half the world can measure a little over it.
    private const double SpanToleranceDegrees = 1e-7;

    public static bool AppliesTo(int srid)
        => GeographicSridClassifier.IsGeographicSrid(srid) || SpatialReferenceExtensions.IsWebMercatorSrid(srid);

    public static string? Validate(byte[] wkb, int srid)
    {
        Geometry parsed;
        try
        {
            parsed = new WKBReader().Read(wkb);
        }
        catch (Exception ex) when (ex is ArgumentException or ParseException
            or IOException or InvalidOperationException or IndexOutOfRangeException)
        {
            return null;
        }

        var finder = new LongEdgeFinder(SpatialReferenceExtensions.IsWebMercatorSrid(srid));
        parsed.Apply(finder);
        return finder.LongEdge is { } edge ? FormatMessage(edge) : null;
    }

    private static string FormatMessage(LineSegment edge)
        => $"Edge {Format(edge.P0)} to {Format(edge.P1)} spans {Format(Span(edge))} degrees of longitude; the limit is 180. "
            + "Split the shape at the antimeridian or add intermediate points.";

    private static string Format(Coordinate position) => $"({Format(position.X)}, {Format(position.Y)})";

    // Adding zero turns a negative zero left by rounding into zero.
    private static string Format(double degrees) => (Math.Round(degrees, 6) + 0d).ToString("0.######", CultureInfo.InvariantCulture);

    private static double Span(LineSegment edge) => Math.Abs(edge.P1.X - edge.P0.X);

    private sealed class LongEdgeFinder(bool isWebMercator) : IGeometryComponentFilter
    {
        public LineSegment? LongEdge { get; private set; }

        public void Filter(Geometry geom)
        {
            if (geom is not LineString line)
            {
                return;
            }

            var points = line.CoordinateSequence;
            for (var index = 1; LongEdge is null && index < points.Count; index++)
            {
                var edge = new LineSegment(LonLat(points, index - 1), LonLat(points, index));
                LongEdge = Span(edge) > MaxSpanDegrees + SpanToleranceDegrees ? edge : null;
            }
        }

        private Coordinate LonLat(CoordinateSequence points, int index)
        {
            var (x, y) = (points.GetX(index), points.GetY(index));
            if (!isWebMercator)
            {
                return new Coordinate(x, y);
            }

            var (longitude, latitude) = WebMercatorMath.WebMercatorToLonLat(x, y);
            return new Coordinate(longitude, latitude);
        }
    }
}
