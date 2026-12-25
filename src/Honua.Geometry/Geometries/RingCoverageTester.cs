// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Index;
using NetTopologySuite.Index.Chain;
using NetTopologySuite.Operation.RelateNG;

namespace Honua.Core.Geometries;

// Tells whether one ring covers another. The tests of all geometries of a request share a budget of work, because
// rings that cross or touch each other in many places make a single test expensive.
internal sealed class RingCoverageTester(long workLimit)
{
    // One unit is a segment level with a tested point, a vertex of the tested ring, a group of envelopes
    // compared in an index, a pair of chains or segments compared.
    internal const long DefaultWorkLimit = 10_000_000;

    // Allows at most 1,000,000 candidate shells.
    internal const int CandidateShellWork = 10;

    // Each vertex of a ring in a full topology comparison, and the comparison itself.
    private const int TopologyVertexWork = 4;
    private const int TopologyComparisonWork = 64;

    private const string InteriorsOverlapPattern = "T********";

    private readonly long _workLimit = workLimit;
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

        var crossings = FindCrossings(shell, ring);
        return !crossings.HasCrossing
            && (!crossings.HasTouch || CompareTopology(shell, ring, RelatePredicate.Covers()));
    }

    // Tells whether the areas inside the two rings share more than an edge or a point.
    public bool InteriorsOverlap(IndexedShell shell, Polygon ring)
    {
        var crossings = FindCrossings(shell, ring);
        if (crossings.HasCrossing)
        {
            return true;
        }

        return crossings.HasTouch
            ? CompareTopology(shell, ring, RelatePredicate.Matches(InteriorsOverlapPattern))
            : Covers(shell, ring.Coordinate) || Contains(ring, shell.Polygon.Coordinate);
    }

    private bool Contains(Polygon ring, Coordinate point)
    {
        Spend(ring.NumPoints);
        return PointLocation.IsInRing(point, ring.Shell.Coordinates);
    }

    // Stops at the first crossing.
    private CrossingDetector FindCrossings(IndexedShell shell, Polygon ring)
    {
        Spend(ring.NumPoints);
        var crossings = new CrossingDetector(this);
        foreach (var chain in MonotoneChainBuilder.GetChains(ring.Shell.Coordinates))
        {
            crossings.Current = chain;
            shell.Chains.Query(chain.Envelope, crossings);
            if (crossings.HasCrossing)
            {
                break;
            }
        }

        return crossings;
    }

    // Rings that only touch can still leave each other at a shared vertex.
    private bool CompareTopology(IndexedShell shell, Polygon ring, TopologyPredicate predicate)
    {
        Spend(TopologyComparisonWork + ((long)TopologyVertexWork * ring.NumPoints));
        return shell.Topology.Evaluate(ring, predicate);
    }

    public void Spend(long work)
    {
        _remainingWork -= work;
        if (_remainingWork < 0)
        {
            throw new RingNestingLimitException(_workLimit);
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

    private sealed class CrossingDetector(RingCoverageTester tester) : MonotoneChainOverlapAction, IEnvelopeIndexVisitor<MonotoneChain>
    {
        private const int TouchPointsPerUnit = 64;

        private readonly RobustLineIntersector _intersector = new();
        private readonly Dictionary<int, int> _touchesByHash = [];

        public MonotoneChain Current { get; set; } = null!;

        public bool HasTouch { get; private set; }

        public bool HasCrossing { get; private set; }

        // One crossing settles the test.
        public bool EnterGroup()
        {
            tester.Spend(1);
            return !HasCrossing;
        }

        public void Visit(MonotoneChain item)
        {
            tester.Spend(1);
            Current.ComputeOverlaps(item, this);
        }

        public override void Overlap(LineSegment seg1, LineSegment seg2)
        {
            tester.Spend(1);
            _intersector.ComputeIntersection(seg1.P0, seg1.P1, seg2.P0, seg2.P1);
            HasCrossing |= _intersector.IsProper;
            for (var i = 0; i < _intersector.IntersectionNum; i++)
            {
                AddTouch(_intersector.GetIntersection(i));
            }
        }

        // The topology comparison goes through the segments that meet at a point, and through the points
        // that share a hash code, one by one. So each touch costs more than the last with its hash code,
        // and each new hash code a little more than the last one.
        private void AddTouch(Coordinate point)
        {
            HasTouch = true;
            var hash = HashCode.Combine(point.GetHashCode());
            var touches = _touchesByHash.GetValueOrDefault(hash) + 1;
            _touchesByHash[hash] = touches;
            tester.Spend(touches == 1 ? 1 + (_touchesByHash.Count / TouchPointsPerUnit) : touches);
        }
    }
}
