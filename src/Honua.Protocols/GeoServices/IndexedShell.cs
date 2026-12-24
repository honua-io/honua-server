// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Chain;
using NetTopologySuite.Index.HPRtree;
using NetTopologySuite.Index.IntervalRTree;

namespace Honua.Protocols.GeoServices;

// A ring that many other rings and points are tested against. Each index is built on first use.
internal sealed class IndexedShell(Polygon polygon)
{
    private SortedPackedIntervalRTree<LineSegment>? _segmentsByY;
    private HPRtree<MonotoneChain>? _chains;

    public Polygon Polygon { get; } = polygon;

    public SortedPackedIntervalRTree<LineSegment> SegmentsByY => _segmentsByY ??= IndexByY(Polygon.Shell.Coordinates);

    public HPRtree<MonotoneChain> Chains => _chains ??= IndexChains(Polygon.Shell.Coordinates);

    private static SortedPackedIntervalRTree<LineSegment> IndexByY(Coordinate[] ring)
    {
        var index = new SortedPackedIntervalRTree<LineSegment>();
        for (var i = 1; i < ring.Length; i++)
        {
            index.Insert(Math.Min(ring[i - 1].Y, ring[i].Y), Math.Max(ring[i - 1].Y, ring[i].Y), new LineSegment(ring[i - 1], ring[i]));
        }

        return index;
    }

    private static HPRtree<MonotoneChain> IndexChains(Coordinate[] ring)
    {
        var index = new HPRtree<MonotoneChain>();
        foreach (var chain in MonotoneChainBuilder.GetChains(ring))
        {
            index.Insert(chain.Envelope, chain);
        }

        index.Build();
        return index;
    }
}
