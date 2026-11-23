// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using NetTopologySuite.IO;

namespace Honua.Infrastructure.Validation;

// A write to a geographic layer must stay inside longitude [-180, 180] and latitude [-90, 90]. A value
// outside it (for example a projected pair sent without a crs) would corrupt the layer extent, bbox
// queries and tiles for every client.
internal static class GeographicCoordinateRange
{
    // The first out-of-range coordinate as a client message, or null when every coordinate is in range.
    // Geometry that cannot be read is left to the geometry validator.
    public static string? FindViolation(byte[] wkb, int srid)
    {
        NetTopologySuite.Geometries.Geometry geometry;
        try
        {
            geometry = new WKBReader().Read(wkb);
        }
        catch (Exception ex) when (ex is ArgumentException or ParseException
            or IOException or InvalidOperationException or IndexOutOfRangeException)
        {
            return null;
        }

        foreach (var coordinate in geometry.Coordinates)
        {
            if (coordinate.X is >= -180d and <= 180d && coordinate.Y is >= -90d and <= 90d)
            {
                continue;
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"Coordinate ({coordinate.X}, {coordinate.Y}) is outside the valid range for EPSG:{srid} (longitude -180 to 180, latitude -90 to 90).");
        }

        return null;
    }
}
