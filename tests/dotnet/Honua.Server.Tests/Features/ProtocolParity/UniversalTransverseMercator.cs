// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Tests.Features.ProtocolParity;

// Inverse UTM (north zones) on the GRS 80 ellipsoid, after Snyder, Map Projections: A Working Manual
// (USGS PP 1395), equations 8-18 to 8-25. Sub-millimetre near the central meridian, far inside the
// comparer's tolerance.
public static class UniversalTransverseMercator
{
    private const double SemiMajorAxis = 6378137.0;
    private const double Flattening = 1.0 / 298.257222101;
    private const double ScaleFactor = 0.9996;
    private const double FalseEasting = 500000.0;
    private const double ZoneWidthDegrees = 6.0;

    public static ParityVertex ToGeographic(ParityVertex projected, int zone)
    {
        var (easting, northing) = (projected.X, projected.Y);
        var eccentricitySquared = Flattening * (2.0 - Flattening);
        var secondEccentricitySquared = eccentricitySquared / (1.0 - eccentricitySquared);
        var centralMeridian = DegreesToRadians((zone * ZoneWidthDegrees) - 183.0);

        var meridionalArc = northing / ScaleFactor;
        var mu = meridionalArc / (SemiMajorAxis * (1.0 - (eccentricitySquared / 4.0)
            - (3.0 * Math.Pow(eccentricitySquared, 2) / 64.0) - (5.0 * Math.Pow(eccentricitySquared, 3) / 256.0)));
        var e1 = (1.0 - Math.Sqrt(1.0 - eccentricitySquared)) / (1.0 + Math.Sqrt(1.0 - eccentricitySquared));
        var footpointLatitude = mu
            + (((3.0 * e1 / 2.0) - (27.0 * Math.Pow(e1, 3) / 32.0)) * Math.Sin(2.0 * mu))
            + (((21.0 * e1 * e1 / 16.0) - (55.0 * Math.Pow(e1, 4) / 32.0)) * Math.Sin(4.0 * mu))
            + (151.0 * Math.Pow(e1, 3) / 96.0 * Math.Sin(6.0 * mu))
            + (1097.0 * Math.Pow(e1, 4) / 512.0 * Math.Sin(8.0 * mu));

        var sine = Math.Sin(footpointLatitude);
        var cosine = Math.Cos(footpointLatitude);
        var c1 = secondEccentricitySquared * cosine * cosine;
        var t1 = Math.Pow(Math.Tan(footpointLatitude), 2);
        var n1 = SemiMajorAxis / Math.Sqrt(1.0 - (eccentricitySquared * sine * sine));
        var r1 = SemiMajorAxis * (1.0 - eccentricitySquared) / Math.Pow(1.0 - (eccentricitySquared * sine * sine), 1.5);
        var d = (easting - FalseEasting) / (n1 * ScaleFactor);

        var latitude = footpointLatitude - (n1 * Math.Tan(footpointLatitude) / r1 * (
            (d * d / 2.0)
            - ((5.0 + (3.0 * t1) + (10.0 * c1) - (4.0 * c1 * c1) - (9.0 * secondEccentricitySquared)) * Math.Pow(d, 4) / 24.0)
            + ((61.0 + (90.0 * t1) + (298.0 * c1) + (45.0 * t1 * t1) - (252.0 * secondEccentricitySquared) - (3.0 * c1 * c1)) * Math.Pow(d, 6) / 720.0)));
        var longitude = centralMeridian + ((d
            - ((1.0 + (2.0 * t1) + c1) * Math.Pow(d, 3) / 6.0)
            + ((5.0 - (2.0 * c1) + (28.0 * t1) - (3.0 * c1 * c1) + (8.0 * secondEccentricitySquared) + (24.0 * t1 * t1)) * Math.Pow(d, 5) / 120.0))
            / cosine);

        return projected with { X = RadiansToDegrees(longitude), Y = RadiansToDegrees(latitude) };
    }

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180.0;

    private static double RadiansToDegrees(double radians) => radians * 180.0 / Math.PI;
}
