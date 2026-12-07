// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.TestKit.Helpers;

// Independent ground-distance checks for analysis tests: Vincenty's inverse formula on the WGS 84
// ellipsoid and the spherical Web Mercator inverse, written without the product's geodesy code.
public static class GeodesicTestOracle
{
    private const double SemiMajor = 6_378_137d;
    private const double Flattening = 1d / 298.257223563d;
    private const double SemiMinor = SemiMajor * (1d - Flattening);
    private const int MaxIterations = 200;
    private const double ConvergenceRadians = 1e-12;

    public static (double Lon, double Lat) WebMercatorToLonLat(double x, double y)
        => (x / SemiMajor * 180d / Math.PI, (2d * Math.Atan(Math.Exp(y / SemiMajor)) - (Math.PI / 2d)) * 180d / Math.PI);

    public static (double X, double Y) LonLatToWebMercator(double lon, double lat)
        => (SemiMajor * lon * Math.PI / 180d, SemiMajor * Math.Log(Math.Tan((Math.PI / 4d) + (lat * Math.PI / 360d))));

    public static double VincentyMeters((double Lon, double Lat) from, (double Lon, double Lat) to)
    {
        var u1 = Math.Atan((1d - Flattening) * Math.Tan(from.Lat * Math.PI / 180d));
        var u2 = Math.Atan((1d - Flattening) * Math.Tan(to.Lat * Math.PI / 180d));
        var (sinU1, cosU1, sinU2, cosU2) = (Math.Sin(u1), Math.Cos(u1), Math.Sin(u2), Math.Cos(u2));
        var longitudeDelta = (to.Lon - from.Lon) * Math.PI / 180d;
        var lambda = longitudeDelta;
        double sinSigma = 0, cosSigma = 0, sigma = 0, cosSqAlpha = 0, cos2SigmaM = 0;
        for (var iteration = 0; iteration < MaxIterations; iteration++)
        {
            var (sinLambda, cosLambda) = (Math.Sin(lambda), Math.Cos(lambda));
            sinSigma = Math.Sqrt(Math.Pow(cosU2 * sinLambda, 2) + Math.Pow((cosU1 * sinU2) - (sinU1 * cosU2 * cosLambda), 2));
            if (sinSigma <= 0d)
            {
                return 0d;
            }

            cosSigma = (sinU1 * sinU2) + (cosU1 * cosU2 * cosLambda);
            sigma = Math.Atan2(sinSigma, cosSigma);
            var sinAlpha = cosU1 * cosU2 * sinLambda / sinSigma;
            cosSqAlpha = 1d - (sinAlpha * sinAlpha);
            cos2SigmaM = cosSqAlpha <= 0d ? 0d : cosSigma - (2d * sinU1 * sinU2 / cosSqAlpha);
            var c = Flattening / 16d * cosSqAlpha * (4d + (Flattening * (4d - (3d * cosSqAlpha))));
            var previous = lambda;
            lambda = longitudeDelta + ((1d - c) * Flattening * sinAlpha
                * (sigma + (c * sinSigma * (cos2SigmaM + (c * cosSigma * (-1d + (2d * cos2SigmaM * cos2SigmaM)))))));
            if (Math.Abs(lambda - previous) < ConvergenceRadians)
            {
                break;
            }
        }

        var uSq = cosSqAlpha * ((SemiMajor * SemiMajor) - (SemiMinor * SemiMinor)) / (SemiMinor * SemiMinor);
        var a = 1d + (uSq / 16384d * (4096d + (uSq * (-768d + (uSq * (320d - (175d * uSq)))))));
        var b = uSq / 1024d * (256d + (uSq * (-128d + (uSq * (74d - (47d * uSq))))));
        var deltaSigma = b * sinSigma * (cos2SigmaM + (b / 4d
            * ((cosSigma * (-1d + (2d * cos2SigmaM * cos2SigmaM)))
                - (b / 6d * cos2SigmaM * (-3d + (4d * sinSigma * sinSigma)) * (-3d + (4d * cos2SigmaM * cos2SigmaM))))));
        return SemiMinor * a * (sigma - deltaSigma);
    }
}
