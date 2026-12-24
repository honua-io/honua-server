// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Geometries;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index.Chain;
using NetTopologySuite.Index.IntervalRTree;
using NetTopologySuite.Operation.RelateNG;

namespace Honua.Protocols.GeoServices;

// A ring that many other rings and points are tested against. Each index is built on first use.
internal sealed class IndexedShell(Polygon polygon)
{
    private SortedPackedIntervalRTree<LineSegment>? _segmentsByY;
    private EnvelopeIndex<MonotoneChain>? _chains;
    private RelateNG? _topology;

    public Polygon Polygon { get; } = polygon;

    public SortedPackedIntervalRTree<LineSegment> SegmentsByY => _segmentsByY ??= IndexByY(Polygon.Shell.Coordinates);

    public EnvelopeIndex<MonotoneChain> Chains => _chains
        ??= new EnvelopeIndex<MonotoneChain>(MonotoneChainBuilder.GetChains(Polygon.Shell.Coordinates), static chain => chain.Envelope);

    public RelateNG Topology => _topology ??= RelateNG.Prepare(Polygon);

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
