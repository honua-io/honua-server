// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Validation;

namespace Honua.Protocols.Ogc.Common;

internal sealed record OgcBboxFilter(
    double MinX,
    double MinY,
    double MaxX,
    double MaxY,
    double? MinZ = null,
    double? MaxZ = null)
{
    private const string MalformedError =
        "bbox must contain four (minx,miny,maxx,maxy) or six (minx,miny,minz,maxx,maxy,maxz) comma-separated finite numbers.";
    private const string OutOfRangeError =
        "bbox values must be within CRS84 bounds (-180,-90,180,90) and ordered as minx,miny,maxx,maxy or minx,miny,minz,maxx,maxy,maxz.";

    internal static bool TryParse(string? value, out OgcBboxFilter? filter, out string? error)
    {
        filter = null;
        error = null;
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

        var (minX, minY, maxX, maxY) = BoundingBoxOrdinates.Horizontal(parsed.Ordinates);
        var candidate = parsed.Ordinates.Length == 6
            ? new OgcBboxFilter(minX, minY, maxX, maxY, parsed.Ordinates[2], parsed.Ordinates[5])
            : new OgcBboxFilter(minX, minY, maxX, maxY);
        if (!candidate.IsWithinCrs84Bounds)
        {
            error = OutOfRangeError;
            return false;
        }

        filter = candidate;
        return true;
    }

    // MinX > MaxX means the box crosses the antimeridian (RFC 7946 section 5.2)
    // and represents the union of [MinX, 180] and [-180, MaxX].
    internal bool IntersectsHorizontally(double west, double south, double east, double north)
    {
        if (south > MaxY || north < MinY)
        {
            return false;
        }

        return MinX > MaxX
            ? east >= MinX || west <= MaxX
            : west <= MaxX && east >= MinX;
    }

    internal bool IntersectsVertically(double bottom, double top)
        => (MaxZ is not { } maxZ || bottom <= maxZ) && (MinZ is not { } minZ || top >= minZ);

    private bool IsWithinCrs84Bounds
        => MinX is >= -180 and <= 180 && MaxX is >= -180 and <= 180
            && MinY is >= -90 and <= 90 && MaxY is >= -90 and <= 90
            && MinY <= MaxY && !(MinZ > MaxZ);
}
