// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.TestKit.Helpers;

// A true-scale plane tangent at 37.5N 122W that stands in for EPSG:2227 (US survey feet) near OriginX/OriginY.
public sealed class StatePlaneFeetTestTransform : ICoordinateTransformService
{
    public const int Srid = 2227;
    public const double OriginX = 6_000_000;
    public const double OriginY = 2_000_000;
    public const double UsSurveyFootMeters = 1200d / 3937d;

    private const int GeodeticSrid = 4326;
    private const double OriginLon = -122.0;
    private const double OriginLat = 37.5;

    private static readonly double LatRadians = OriginLat * Math.PI / 180;
    private static readonly double MetersPerDegreeLat = 111_132.92 - (559.82 * Math.Cos(2 * LatRadians)) + (1.175 * Math.Cos(4 * LatRadians));
    private static readonly double MetersPerDegreeLon = (111_412.84 * Math.Cos(LatRadians)) - (93.5 * Math.Cos(3 * LatRadians));

    public static (double Lon, double Lat) ToGeodetic(double x, double y)
        => (OriginLon + ((x - OriginX) * UsSurveyFootMeters / MetersPerDegreeLon),
            OriginLat + ((y - OriginY) * UsSurveyFootMeters / MetersPerDegreeLat));

    public static (double X, double Y) FromGeodetic(double lon, double lat)
        => (OriginX + ((lon - OriginLon) * MetersPerDegreeLon / UsSurveyFootMeters),
            OriginY + ((lat - OriginLat) * MetersPerDegreeLat / UsSurveyFootMeters));

    public ValueTask<(double MinX, double MinY, double MaxX, double MaxY)?> TransformExtentAsync(
        double minX, double minY, double maxX, double maxY, int fromSrid, int toSrid, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<(double, double, double, double)?>(null);

    public ValueTask<(double X, double Y)?> TransformPointAsync(
        double x, double y, int fromSrid, int toSrid, CancellationToken cancellationToken = default)
    {
        (double X, double Y)? result = (fromSrid, toSrid) switch
        {
            (Srid, GeodeticSrid) => ToGeodetic(x, y),
            (GeodeticSrid, Srid) => FromGeodetic(x, y),
            _ => null,
        };
        return ValueTask.FromResult(result);
    }
}
