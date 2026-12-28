// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Shared.Models;

public static class GeographicEnvelope
{
    // When the span crosses the antimeridian, west is the eastern piece's west edge and is greater than east.
    public readonly record struct Normalized(
        double West,
        double South,
        double East,
        double North,
        bool CrossesAntimeridian);

    public static bool TryNormalize(
        double minX,
        double minY,
        double maxX,
        double maxY,
        out Normalized normalized,
        out string? error)
    {
        normalized = default;
        error = null;

        if (!double.IsFinite(minX) || !double.IsFinite(minY) || !double.IsFinite(maxX) || !double.IsFinite(maxY))
        {
            error = "Envelope coordinates must be finite.";
            return false;
        }

        if (minY > maxY)
        {
            error = "Envelope latitude range is invalid.";
            return false;
        }

        // A zoomed-out map asks for more than the world. An envelope that misses the world altogether is a mistake,
        // usually swapped axes.
        if (minY > 90d || maxY < -90d)
        {
            error = "Geographic latitude values must be between -90 and 90 degrees.";
            return false;
        }

        minY = Math.Max(minY, -90d);
        maxY = Math.Min(maxY, 90d);

        var width = maxX - minX;
        if (width < 0d)
        {
            if (minX < -180d || minX > 180d || maxX < -180d || maxX > 180d)
            {
                error = "Geographic longitude values must be between -180 and 180 degrees.";
                return false;
            }

            normalized = new Normalized(minX, minY, maxX, maxY, CrossesAntimeridian: true);
            return true;
        }

        if (width >= 360d)
        {
            normalized = new Normalized(-180d, minY, 180d, maxY, CrossesAntimeridian: false);
            return true;
        }

        normalized = WrapWithinWorld(minX, maxX, (minY, maxY));
        return true;
    }

    private static Normalized WrapWithinWorld(double minX, double maxX, (double MinY, double MaxY) lat)
    {
        // Deriving the east bound from the width would round it below the requested one.
        var worldOffset = WorldOffset(minX);
        var west = minX - worldOffset;
        var east = maxX - worldOffset;
        if (east > 180d)
        {
            var wrappedEast = maxX - (worldOffset + 360d);
            if (wrappedEast <= -180d + 1e-12 && maxX - minX < 360d
                && BitConverter.DoubleToInt64Bits(WrapLongitude(maxX)) == BitConverter.DoubleToInt64Bits(-180d))
            {
                return new Normalized(west, lat.MinY, 180d, lat.MaxY, CrossesAntimeridian: false);
            }

            return new Normalized(west, lat.MinY, wrappedEast, lat.MaxY, CrossesAntimeridian: true);
        }

        return new Normalized(west, lat.MinY, east, lat.MaxY, CrossesAntimeridian: false);
    }

    public static double WrapLongitude(double longitude)
        => longitude - WorldOffset(longitude);

    private static double WorldOffset(double longitude)
        => 360d * Math.Floor((longitude + 180d) / 360d);
}
