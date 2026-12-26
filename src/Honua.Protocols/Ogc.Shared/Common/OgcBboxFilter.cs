// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Validation;

namespace Honua.Protocols.Ogc.Common;

internal sealed record OgcBboxFilter
{
    public required double MinX { get; init; }

    public required double MinY { get; init; }

    public required double MaxX { get; init; }

    public required double MaxY { get; init; }

    public double? MinZ { get; init; }

    public double? MaxZ { get; init; }

    private const string MalformedError =
        "bbox must contain four (minx,miny,maxx,maxy) or six (minx,miny,minz,maxx,maxy,maxz) comma-separated finite numbers.";
    private const string OutOfRangeError =
        "bbox values must be within CRS84 bounds (-180,-90,180,90) and ordered as minx,miny,maxx,maxy or minx,miny,minz,maxx,maxy,maxz.";
    private const string UnsupportedCrsError =
        "bbox-crs must be CRS84 (http://www.opengis.net/def/crs/OGC/1.3/CRS84) or CRS84h (http://www.opengis.net/def/crs/OGC/0/CRS84h).";
    private const string TwoDimensionalBboxError =
        "bbox must contain four ordinates when bbox-crs is 2D CRS84; use CRS84h for six-ordinate bounding volumes.";

    private const string Crs84Http = "http://www.opengis.net/def/crs/OGC/1.3/CRS84";
    private const string Crs84Https = "https://www.opengis.net/def/crs/OGC/1.3/CRS84";
    private const string Crs84hHttp = "http://www.opengis.net/def/crs/OGC/0/CRS84h";
    private const string Crs84hHttps = "https://www.opengis.net/def/crs/OGC/0/CRS84h";

    internal static bool TryParse(string? value, out OgcBboxFilter? filter, out string? error)
        => TryParse(value, bboxCrs: null, out filter, out error);

    internal static bool TryParse(string? value, string? bboxCrs, out OgcBboxFilter? filter, out string? error)
    {
        filter = null;
        error = null;
        var isTwoDimensionalCrs = false;
        if (!string.IsNullOrWhiteSpace(bboxCrs))
        {
            var normalizedCrs = bboxCrs.Trim();
            if (string.Equals(normalizedCrs, Crs84Http, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalizedCrs, Crs84Https, StringComparison.OrdinalIgnoreCase))
            {
                isTwoDimensionalCrs = true;
            }
            else if (!string.Equals(normalizedCrs, Crs84hHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(normalizedCrs, Crs84hHttps, StringComparison.OrdinalIgnoreCase))
            {
                error = UnsupportedCrsError;
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var parsed = BoundingBoxOrdinates.Parse(value);
        if (!parsed.Succeeded)
        {
            error = MalformedError;
            return false;
        }

        if (isTwoDimensionalCrs && parsed.Ordinates.Length == 6)
        {
            error = TwoDimensionalBboxError;
            return false;
        }

        var (minX, minY, maxX, maxY) = BoundingBoxOrdinates.Horizontal(parsed.Ordinates);
        var candidate = parsed.Ordinates.Length == 6
            ? new OgcBboxFilter { MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY, MinZ = parsed.Ordinates[2], MaxZ = parsed.Ordinates[5] }
            : new OgcBboxFilter { MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY };
        if (!candidate.IsWithinCrs84Bounds)
        {
            error = OutOfRangeError;
            return false;
        }

        filter = candidate;
        return true;
    }

    // MinX > MaxX (or west > east) means the box crosses the antimeridian (RFC 7946 section 5.2)
    // and represents the union of [min, 180] and [-180, max].
    internal bool IntersectsHorizontally(double west, double south, double east, double north)
    {
        if (south > MaxY || north < MinY)
        {
            return false;
        }

        var queryWraps = MinX > MaxX;
        var extentWraps = west > east;
        if (queryWraps && extentWraps)
        {
            return true;
        }

        if (queryWraps)
        {
            return east >= MinX || west <= MaxX;
        }

        return extentWraps
            ? MaxX >= west || MinX <= east
            : west <= MaxX && east >= MinX;
    }

    internal bool IntersectsVertically(double bottom, double top)
        => (MaxZ is not { } maxZ || bottom <= maxZ) && (MinZ is not { } minZ || top >= minZ);

    private bool IsWithinCrs84Bounds
        => MinX is >= -180 and <= 180 && MaxX is >= -180 and <= 180
            && MinY is >= -90 and <= 90 && MaxY is >= -90 and <= 90
            && MinY <= MaxY && !(MinZ > MaxZ);
}
