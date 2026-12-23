// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.Cog;

// EPSG:32633 to and from EPSG:4326 and EPSG:3857 by the Krueger series (fourth order, sub-millimetre inside
// the zone), so unit tests reproject without PostGIS and without the reference tiles' own PROJ library.
internal sealed class Utm33TransformService : ICoordinateTransformService
{
    private const double SemiMajorAxis = 6_378_137.0;
    private const double Flattening = 1.0 / 298.257223563;
    private const double Scale = 0.9996;
    private const double FalseEasting = 500_000.0;
    private const double CentralMeridian = 15.0 * Math.PI / 180.0;
    private const double N = Flattening / (2.0 - Flattening);

    private static readonly double Eccentricity = Math.Sqrt(Flattening * (2.0 - Flattening));
    private static readonly double RectifyingRadius = SemiMajorAxis / (1.0 + N) * (1.0 + (N * N / 4.0) + (N * N * N * N / 64.0));

    private static readonly double[] Forward =
    [
        (N / 2.0) - (2.0 / 3.0 * N * N) + (5.0 / 16.0 * N * N * N) + (41.0 / 180.0 * N * N * N * N),
        (13.0 / 48.0 * N * N) - (3.0 / 5.0 * N * N * N) + (557.0 / 1440.0 * N * N * N * N),
        (61.0 / 240.0 * N * N * N) - (103.0 / 140.0 * N * N * N * N),
        49561.0 / 161280.0 * N * N * N * N,
    ];

    private static readonly double[] Inverse =
    [
        (N / 2.0) - (2.0 / 3.0 * N * N) + (37.0 / 96.0 * N * N * N) - (1.0 / 360.0 * N * N * N * N),
        (1.0 / 48.0 * N * N) + (1.0 / 15.0 * N * N * N) - (437.0 / 1440.0 * N * N * N * N),
        (17.0 / 480.0 * N * N * N) - (37.0 / 840.0 * N * N * N * N),
        4397.0 / 161280.0 * N * N * N * N,
    ];

    private int _batchCount;

    public int BatchCount => Volatile.Read(ref _batchCount);

    public bool Fails { get; init; }

    public ValueTask<bool> TransformPointsAsync(double[] xs, double[] ys, int fromSrid, int toSrid, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _batchCount);
        if (Fails)
        {
            return ValueTask.FromResult(false);
        }

        for (var i = 0; i < xs.Length; i++)
        {
            (xs[i], ys[i]) = Transform((xs[i], ys[i]), (fromSrid, toSrid));
        }

        return ValueTask.FromResult(true);
    }

    public ValueTask<(double X, double Y)?> TransformPointAsync(double x, double y, int fromSrid, int toSrid, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<(double X, double Y)?>(Fails ? null : Transform((x, y), (fromSrid, toSrid)));

    public ValueTask<(double MinX, double MinY, double MaxX, double MaxY)?> TransformExtentAsync(
        double minX, double minY, double maxX, double maxY, int fromSrid, int toSrid, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public static (double X, double Y) Transform((double X, double Y) point, (int From, int To) srids)
    {
        var (longitude, latitude) = srids.From switch
        {
            32633 => FromUtm(point),
            3857 => (point.X / SemiMajorAxis, (2.0 * Math.Atan(Math.Exp(point.Y / SemiMajorAxis))) - (Math.PI / 2.0)),
            4326 => (double.DegreesToRadians(point.X), double.DegreesToRadians(point.Y)),
            _ => throw new NotSupportedException(),
        };
        return srids.To switch
        {
            32633 => ToUtm(longitude, latitude),
            3857 => (longitude * SemiMajorAxis, SemiMajorAxis * Math.Log(Math.Tan((Math.PI / 4.0) + (latitude / 2.0)))),
            4326 => (double.RadiansToDegrees(longitude), double.RadiansToDegrees(latitude)),
            _ => throw new NotSupportedException(),
        };
    }

    private static (double X, double Y) ToUtm(double longitude, double latitude)
    {
        var sine = Math.Sin(latitude);
        var t = Math.Sinh(Math.Atanh(sine) - (Eccentricity * Math.Atanh(Eccentricity * sine)));
        var xi = Math.Atan2(t, Math.Cos(longitude - CentralMeridian));
        var eta = Math.Atanh(Math.Sin(longitude - CentralMeridian) / Math.Sqrt(1.0 + (t * t)));
        var (northing, easting) = (xi, eta);
        for (var j = 1; j <= Forward.Length; j++)
        {
            northing += Forward[j - 1] * Math.Sin(2 * j * xi) * Math.Cosh(2 * j * eta);
            easting += Forward[j - 1] * Math.Cos(2 * j * xi) * Math.Sinh(2 * j * eta);
        }

        return (FalseEasting + (Scale * RectifyingRadius * easting), Scale * RectifyingRadius * northing);
    }

    private static (double Longitude, double Latitude) FromUtm((double X, double Y) point)
    {
        var xi = point.Y / (Scale * RectifyingRadius);
        var eta = (point.X - FalseEasting) / (Scale * RectifyingRadius);
        var (xiPrime, etaPrime) = (xi, eta);
        for (var j = 1; j <= Inverse.Length; j++)
        {
            xiPrime -= Inverse[j - 1] * Math.Sin(2 * j * xi) * Math.Cosh(2 * j * eta);
            etaPrime -= Inverse[j - 1] * Math.Cos(2 * j * xi) * Math.Sinh(2 * j * eta);
        }

        var conformal = Math.Asin(Math.Sin(xiPrime) / Math.Cosh(etaPrime));
        var latitude = conformal;
        for (var iteration = 0; iteration < 8; iteration++)
        {
            latitude = Math.Asin(Math.Tanh(Math.Atanh(Math.Sin(conformal)) + (Eccentricity * Math.Atanh(Eccentricity * Math.Sin(latitude)))));
        }

        return (CentralMeridian + Math.Atan2(Math.Sinh(etaPrime), Math.Cos(xiPrime)), latitude);
    }
}
