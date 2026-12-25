// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.Index.Chain;

namespace Honua.Core.Geometries;

// Counts the pairs of segments that could cross, within and between the given geometries.
// Segments are grouped into monotone chains, which cannot cross themselves, and the chains are
// indexed by envelope. Every chain whose envelope a query meets, and every pair of segments
// whose envelopes overlap, is one unit of work; every crossing lies in one such pair, so the
// count bounds the crossings an engine can find. Counting stops once the limit is passed, and
// when the queries compare many envelopes without a match, which counts as passing the limit: the
// work is O(n log n + limit) and the memory O(n) for n segments. Inside one comparison of two
// chains NTS also tests the envelopes of their halves; those tests are not counted, so one counted
// unit can cost up to a few hundred cheap envelope tests.
public static class OverlayCandidatePairs
{
    // NTS compares two chains without a way to stop part-way, so a chain holds at most this many
    // segments and one comparison adds at most its square to the count.
    public const int MaxChainSegments = 64;

    // Groups of envelopes the queries may compare for each chain, on average, besides one for each unit
    // of the limit. Ordinary geometry needs a few.
    private const int IndexGroupsPerChain = 32;

    // Returns the pairs counted, or a number past the limit once the limit is passed.
    public static long Count(IReadOnlyList<Geometry> inputs, long limit)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        return CountLines(LinesOf(inputs), limit);
    }

    // Returns the segments that cross away from their ends, or a number past the limit once the limit
    // is passed. The caller bounds the work with Count first.
    public static long CountCrossings(IReadOnlyList<Geometry> inputs, long limit)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        return CountWith(new CrossingCounter(limit), BuildChains(LinesOf(inputs)));
    }

    // Returns the vertices an overlay adds to its inputs: one on each segment that another segment meets
    // away from its ends. Past the limit it returns a number past the limit. The caller bounds the work
    // with Count first.
    public static long CountAddedVertices(IReadOnlyList<Geometry> inputs, long limit)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        return CountWith(new AddedVertexCounter(limit), BuildChains(LinesOf(inputs)));
    }

    // The same count over lines given as coordinates, such as the curves a buffer is about to node.
    public static long CountLines(IEnumerable<Coordinate[]> lines, long limit)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var chains = BuildChains(lines);
        return CountWith(new PairCounter(limit, indexGroups: (long)chains.Count * IndexGroupsPerChain), chains);
    }

    private static IEnumerable<Coordinate[]> LinesOf(IReadOnlyList<Geometry> inputs)
        => inputs.SelectMany(LinearComponentExtracter.GetLines).Select(static line => line.Coordinates);

    private static long CountWith(Counter counter, List<MonotoneChain> chains)
    {
        var index = new EnvelopeIndex<MonotoneChain>(chains, static chain => chain.Envelope);
        foreach (var chain in chains)
        {
            if (counter.Spent)
            {
                break;
            }

            counter.Current = chain;
            index.Query(chain.Envelope, counter);
        }

        return counter.Total;
    }

    private static List<MonotoneChain> BuildChains(IEnumerable<Coordinate[]> lines)
    {
        var chains = new List<MonotoneChain>();
        foreach (var points in lines.Where(static points => points.Length > 1))
        {
            foreach (var chain in MonotoneChainBuilder.GetChains(points))
            {
                for (var start = chain.StartIndex; start < chain.EndIndex; start += MaxChainSegments)
                {
                    var end = Math.Min(start + MaxChainSegments, chain.EndIndex);
                    chains.Add(new MonotoneChain(points, start, end, null) { Id = chains.Count });
                }
            }
        }

        return chains;
    }

    private abstract class Counter(long limit) : MonotoneChainOverlapAction, IEnvelopeIndexVisitor<MonotoneChain>
    {
        public MonotoneChain Current { get; set; } = null!;

        public long Total { get; protected set; }

        public bool Spent => Total > limit;

        public virtual bool EnterGroup() => !Spent;

        public void Visit(MonotoneChain item)
        {
            // Each pair is counted once, from its lower chain. A visit from the higher chain, or to
            // itself, mirrors a counted one, so uncounted visits are at most the counted ones plus n.
            if (Spent || item.Id <= Current.Id)
            {
                return;
            }

            CountChainPair();
            Current.ComputeOverlaps(item, this);
        }

        protected virtual void CountChainPair()
        {
        }
    }

    private sealed class PairCounter(long limit, long indexGroups) : Counter(limit)
    {
        private readonly long _limit = limit;
        private long _remainingGroups = indexGroups + Math.Min(limit, long.MaxValue - indexGroups);

        public override bool EnterGroup()
        {
            if (--_remainingGroups < 0)
            {
                Total = _limit + 1;
            }

            return base.EnterGroup();
        }

        // The base action reads each candidate pair of segments and passes them here.
        public override void Overlap(LineSegment seg1, LineSegment seg2) => Total++;

        protected override void CountChainPair() => Total++;
    }

    private sealed class AddedVertexCounter(long limit) : Counter(limit)
    {
        private readonly RobustLineIntersector _intersector = new();

        public override void Overlap(LineSegment seg1, LineSegment seg2)
        {
            _intersector.ComputeIntersection(seg1.P0, seg1.P1, seg2.P0, seg2.P1);
            Total += (_intersector.IsInteriorIntersection(0) ? 1 : 0) + (_intersector.IsInteriorIntersection(1) ? 1 : 0);
        }
    }

    private sealed class CrossingCounter(long limit) : Counter(limit)
    {
        private readonly RobustLineIntersector _intersector = new();

        public override void Overlap(LineSegment seg1, LineSegment seg2)
        {
            _intersector.ComputeIntersection(seg1.P0, seg1.P1, seg2.P0, seg2.P1);
            if (_intersector.IsProper)
            {
                Total++;
            }
        }
    }
}
