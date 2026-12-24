// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;
using NetTopologySuite.Index.IntervalRTree;
using NetTopologySuite.Noding;

namespace Honua.Protocols.GeoServices;

// A ring that many other rings and points are tested against. Each index is built on first use.
internal sealed class IndexedShell(Polygon polygon)
{
    private SortedPackedIntervalRTree<LineSegment>? _segmentsByY;
    private MCIndexSegmentSetMutualIntersector? _segments;

    public Polygon Polygon { get; } = polygon;

    public SortedPackedIntervalRTree<LineSegment> SegmentsByY => _segmentsByY ??= IndexByY(Polygon.Shell.Coordinates);

    public MCIndexSegmentSetMutualIntersector Segments
        => _segments ??= new MCIndexSegmentSetMutualIntersector(SegmentStringUtil.ExtractSegmentStrings(Polygon));

    private static SortedPackedIntervalRTree<LineSegment> IndexByY(Coordinate[] ring)
    {
        var index = new SortedPackedIntervalRTree<LineSegment>();
        for (var i = 1; i < ring.Length; i++)
        {
            index.Insert(Math.Min(ring[i - 1].Y, ring[i].Y), Math.Max(ring[i - 1].Y, ring[i].Y), new LineSegment(ring[i - 1], ring[i]));
        }

        return index;
    }
}
