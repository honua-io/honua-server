// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Geometries;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;

namespace Honua.Protocols.GeoServices.GeometryService.Services;

// Counts the holes that joining areas can leave.
internal static class JoinedAreaHoles
{
    // A crossing adds a vertex to both of its segments and closes at most one hole.
    private const int VerticesPerCrossing = 2;

    public static long CountAtMost(IReadOnlyCollection<Polygon> areas, long addedVertices)
        => areas.Sum(static area => (long)area.NumInteriorRings) + (addedVertices / VerticesPerCrossing) + CountClosedByMatchingCorners(areas);

    // Counts the places where an area crosses or touches itself. Past the limit it returns a number past
    // the limit. The caller bounds the work with OverlayCandidatePairs.Count first.
    public static long CountSelfContacts(Polygon area, long limit)
        => ((OverlayCandidatePairs.CountAddedVertices([area], (limit + 1) * VerticesPerCrossing) + 1) / VerticesPerCrossing)
            + CountClosedByMatchingCorners([area]);

    // Rings that enclose something and share no corner have as many different segments as corners together.
    // Each segment beyond that closes at most one gap between areas whose corners match. A flat ring, which
    // runs along a line and back, has one segment less than corners.
    private static long CountClosedByMatchingCorners(IReadOnlyCollection<Polygon> areas)
    {
        var rings = areas.SelectMany(LinearComponentExtracter.GetLines).Select(static ring => ring.Coordinates).ToArray();
        var flatRings = rings.LongCount(static ring => CountDistinct(SegmentsOf(ring)) < CountDistinct(CornersOf(ring)));
        var segments = CountDistinct([.. rings.SelectMany(SegmentsOf)]);
        var corners = CountDistinct([.. rings.SelectMany(CornersOf)]);
        return Math.Max(0, segments - corners + flatRings);
    }

    private static (double X, double Y)[] CornersOf(Coordinate[] ring) => [.. ring.Select(static corner => (corner.X, corner.Y))];

    private static ((double X, double Y) From, (double X, double Y) To)[] SegmentsOf(Coordinate[] ring)
        => [.. ring.Zip(ring.Skip(1), SegmentBetween).Where(static segment => segment.From != segment.To)];

    // The same value for both directions of a segment.
    private static ((double X, double Y) From, (double X, double Y) To) SegmentBetween(Coordinate first, Coordinate second)
        => first.CompareTo(second) <= 0
            ? ((first.X, first.Y), (second.X, second.Y))
            : ((second.X, second.Y), (first.X, first.Y));

    // Sorts instead of hashing, so that no choice of values makes it slow.
    private static long CountDistinct<T>(T[] values)
        where T : IComparable<T>
    {
        Array.Sort(values);
        return values.Length == 0 ? 0 : 1 + values.Zip(values.Skip(1)).LongCount(static pair => pair.First.CompareTo(pair.Second) != 0);
    }
}
