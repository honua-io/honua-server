// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Geoprocessing.Execution;

internal sealed record RegionBbox
{
    internal required double MinX { get; init; }

    internal required double MinY { get; init; }

    internal required double MaxX { get; init; }

    internal required double MaxY { get; init; }

    private const double MaxLongitude = 180.0;
    private const double MaxLatitude = 90.0;

    internal bool CrossesAntimeridian => MinX > MaxX;

    // A blank ordinate is rejected rather than skipped, which would shift the remaining ones into its place.
    internal static RegionBbox? TryParse(string bbox)
    {
        var parts = bbox.Split(',', StringSplitOptions.TrimEntries);
        var ordinates = new double[4];
        if (parts.Length != ordinates.Length)
        {
            return null;
        }

        for (var i = 0; i < ordinates.Length; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out ordinates[i])
                || !double.IsFinite(ordinates[i]))
            {
                return null;
            }
        }

        return new RegionBbox { MinX = ordinates[0], MinY = ordinates[1], MaxX = ordinates[2], MaxY = ordinates[3] };
    }

    internal string? DescribeInvalidExtent()
    {
        if (MinY > MaxY)
        {
            return "minY must not be greater than maxY";
        }

        return CrossesAntimeridian && !HasLongitudeLatitudeOrdinates
            ? "minX may be greater than maxX only for longitudes, where the box crosses the antimeridian"
            : null;
    }

    internal bool AppliesTo(NtsGeometry geometry)
        => !CrossesAntimeridian
            || geometry.SRID <= 0
            || GeographicSridClassifier.IsGeographicOrUnlistedGeographicRangeSrid(geometry.SRID);

    internal NtsGeometry ToGeometry()
    {
        var factory = new GeometryFactory();
        if (!CrossesAntimeridian)
        {
            return factory.ToGeometry(new Envelope(MinX, MaxX, MinY, MaxY));
        }

        NtsGeometry[] sides =
        [
            factory.ToGeometry(new Envelope(MinX, MaxLongitude, MinY, MaxY)),
            factory.ToGeometry(new Envelope(-MaxLongitude, MaxX, MinY, MaxY)),
        ];

        // A side of zero width is a line; mixing it with a polygon would give a collection that predicates reject.
        var dimension = sides.Max(side => side.Dimension);
        return factory.BuildGeometry(sides.Where(side => side.Dimension == dimension));
    }

    private bool HasLongitudeLatitudeOrdinates
        => Math.Abs(MinX) <= MaxLongitude && Math.Abs(MaxX) <= MaxLongitude
            && Math.Abs(MinY) <= MaxLatitude && Math.Abs(MaxY) <= MaxLatitude;
}
