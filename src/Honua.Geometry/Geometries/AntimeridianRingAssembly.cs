// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;

namespace Honua.Core.Geometries;

// Assembles polygons from rings whose direction marks their role: clockwise rings are shells, counter-clockwise rings
// are holes. A ring that crosses the antimeridian can read with the wrong direction and extent in longitudes of -180 to
// 180, so the rings are also read in unwrapped longitudes, and the reading that fits their directions better is used.
// The result keeps the written coordinates.
internal static class AntimeridianRingAssembly
{
    private enum DirectionFit
    {
        HoleOutsideEveryShell,
        OneDirectionOnly,
        EveryHoleInAShell
    }

    internal static Geometry Assemble(IReadOnlyList<LinearRing> rings, int sourceSrid, Func<IReadOnlyList<LinearRing>, Geometry> assemble)
    {
        ArgumentNullException.ThrowIfNull(rings);
        ArgumentNullException.ThrowIfNull(assemble);
        if (rings.Count < 2 || !GeographicSridClassifier.IsGeographicSrid(sourceSrid) || !rings.Any(AntimeridianCutter.CrossesAntimeridian))
        {
            return assemble(rings);
        }

        var unwrappedRings = Unwrap(rings);
        var written = assemble(rings);
        var unwrapped = assemble(unwrappedRings);
        return FitOf(unwrappedRings, unwrapped) >= FitOf(rings, written) ? WithWrittenRings(unwrapped) : written;
    }

    private static LinearRing[] Unwrap(IReadOnlyList<LinearRing> rings)
        => [.. AntimeridianCutter.UnwrapRings([.. rings.Select(static ring => ring.Coordinates)])
            .Select((coordinates, index) =>
            {
                var unwrapped = rings[index].Factory.CreateLinearRing(coordinates);
                unwrapped.UserData = rings[index];
                return unwrapped;
            })];

    private static DirectionFit FitOf(IReadOnlyList<LinearRing> rings, Geometry assembled)
    {
        var holes = rings.Count(static ring => Orientation.IsCCW(ring.CoordinateSequence));
        if (holes == 0 || holes == rings.Count)
        {
            return DirectionFit.OneDirectionOnly;
        }

        return PolygonsOf(assembled).All(static polygon => !Orientation.IsCCW(polygon.ExteriorRing.CoordinateSequence))
            ? DirectionFit.EveryHoleInAShell
            : DirectionFit.HoleOutsideEveryShell;
    }

    private static Geometry WithWrittenRings(Geometry unwrapped)
    {
        var polygons = PolygonsOf(unwrapped)
            .Select(static polygon => polygon.Factory.CreatePolygon(
                WrittenRing(polygon.ExteriorRing), [.. polygon.InteriorRings.Select(WrittenRing)]))
            .ToArray();
        return polygons.Length == 1 ? polygons[0] : unwrapped.Factory.CreateMultiPolygon(polygons);
    }

    private static LinearRing WrittenRing(LineString unwrapped) => (LinearRing)unwrapped.UserData;

    private static IEnumerable<Polygon> PolygonsOf(Geometry assembled)
        => Enumerable.Range(0, assembled.NumGeometries).Select(index => (Polygon)assembled.GetGeometryN(index));
}
