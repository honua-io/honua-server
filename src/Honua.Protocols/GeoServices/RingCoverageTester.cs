// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index;
using NetTopologySuite.Index.Chain;

namespace Honua.Protocols.GeoServices;

// Tells whether one ring covers another. All tests of one geometry share a budget of work, because
// rings that cross or touch each other in many places make a single test expensive.
internal sealed class RingCoverageTester(long workLimit)
{
    // One unit is a candidate shell, a segment level with a tested point, a vertex looked up in the
    // segment index of the covering ring, a pair of segments compared, or a vertex of either ring in a
    // full topology comparison.
    internal const long DefaultWorkLimit = 10_000_000;

    // A full topology comparison of two small rings still costs about this many units.
    private const int TopologyComparisonWork = 64;

    private long _remainingWork = workLimit;

    public bool Covers(IndexedShell shell, Coordinate point)
    {
        var counter = new RayCrossingCounter(point);
        shell.SegmentsByY.Query(point.Y, point.Y, new CrossedSegmentVisitor(this, counter));
        return counter.Location != Location.Exterior;
    }

    public bool Covers(IndexedShell shell, Polygon ring)
    {
        if (!Covers(shell, ring.Coordinate))
        {
            return false;
        }

        Spend(ring.NumPoints);
        var crossings = new CrossingDetector(this);
        foreach (var chain in MonotoneChainBuilder.GetChains(ring.Shell.Coordinates))
        {
            crossings.Current = chain;
            shell.Chains.Query(chain.Envelope, crossings);
            if (crossings.HasCrossing)
            {
                return false;
            }
        }

        return !crossings.HasTouch || CoversTouchingRing(shell.Polygon, ring);
    }

    // Rings that only touch can still leave each other at a shared vertex.
    private bool CoversTouchingRing(Geometry shell, Polygon ring)
    {
        Spend(TopologyComparisonWork + shell.NumPoints + ring.NumPoints);
        try
        {
            return shell.Covers(ring);
        }
        catch (TopologyException)
        {
            // A ring that crosses itself has no inside to compare.
            return false;
        }
    }

    public void Spend(long work)
    {
        _remainingWork -= work;
        if (_remainingWork < 0)
        {
            throw new ArgumentException("Polygon geometry exceeds shell containment complexity limit.");
        }
    }

    private sealed class CrossedSegmentVisitor(RingCoverageTester tester, RayCrossingCounter counter) : IItemVisitor<LineSegment>
    {
        public void VisitItem(LineSegment item)
        {
            tester.Spend(1);
            counter.CountSegment(item.P0, item.P1);
        }
    }

    private sealed class CrossingDetector(RingCoverageTester tester) : MonotoneChainOverlapAction, IItemVisitor<MonotoneChain>
    {
        private readonly RobustLineIntersector _intersector = new();

        public MonotoneChain Current { get; set; } = null!;

        public bool HasTouch { get; private set; }

        public bool HasCrossing { get; private set; }

        // One crossing settles the test, so the chains after it are skipped.
        public void VisitItem(MonotoneChain item)
        {
            tester.Spend(1);
            if (!HasCrossing)
            {
                Current.ComputeOverlaps(item, this);
            }
        }

        public override void Overlap(LineSegment seg1, LineSegment seg2)
        {
            tester.Spend(1);
            _intersector.ComputeIntersection(seg1.P0, seg1.P1, seg2.P0, seg2.P1);
            HasCrossing |= _intersector.IsProper;
            HasTouch |= _intersector.HasIntersection;
        }
    }
}
