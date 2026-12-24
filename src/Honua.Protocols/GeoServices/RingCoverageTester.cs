// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index;
using NetTopologySuite.Noding;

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
        shell.Segments.Process(SegmentStringUtil.ExtractSegmentStrings(ring), crossings);
        if (crossings.IsDone)
        {
            return false;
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

    private sealed class CrossingDetector(RingCoverageTester tester) : ISegmentIntersector
    {
        private readonly RobustLineIntersector _intersector = new();

        public bool HasTouch { get; private set; }

        // A proper crossing settles the test, so the search stops there.
        public bool IsDone { get; private set; }

        public void ProcessIntersections(ISegmentString e0, int segIndex0, ISegmentString e1, int segIndex1)
        {
            tester.Spend(1);
            _intersector.ComputeIntersection(
                e0.Coordinates[segIndex0],
                e0.Coordinates[segIndex0 + 1],
                e1.Coordinates[segIndex1],
                e1.Coordinates[segIndex1 + 1]);
            IsDone |= _intersector.IsProper;
            HasTouch |= _intersector.HasIntersection;
        }
    }
}
