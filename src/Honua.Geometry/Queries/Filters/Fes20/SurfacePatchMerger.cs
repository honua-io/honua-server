// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using Honua.Core.Geometries;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.Noding;
using NetTopologySuite.Operation.Union;

namespace Honua.Core.Queries.Filters.Fes20;

// Patches share their borders, which a multipolygon may not, so they are merged into one area.
// Patches of a valid surface do not cross. Every crossing makes a merge more expensive, so all merges
// of one XML document share a small allowance for rounding, and a budget of segment pairs that could cross.
internal sealed class SurfacePatchMerger
{
    internal const long MaxCandidatePairsPerDocument = 25_000;
    internal const int MaxCrossingsPerDocument = 100;

    private long _remainingPairs = MaxCandidatePairsPerDocument;
    private int _remainingCrossings = MaxCrossingsPerDocument;

    public static SurfacePatchMerger For(XElement element)
    {
        var root = element.AncestorsAndSelf().Last();
        if (root.Annotation<SurfacePatchMerger>() is { } existing)
        {
            return existing;
        }

        var merger = new SurfacePatchMerger();
        root.AddAnnotation(merger);
        return merger;
    }

    public Geometry Merge(List<Polygon> patches, GeometryFactory geometryFactory)
    {
        _remainingPairs -= OverlayCandidatePairs.Count(patches, Math.Max(_remainingPairs, 0));
        if (_remainingPairs < 0)
        {
            throw Fes20ParseException.Reportable("Surface patches meet each other in more places than a filter supports.");
        }

        SpendCrossings(patches);
        return UnaryUnionOp.Union(patches, geometryFactory);
    }

    private void SpendCrossings(List<Polygon> patches)
    {
        var counter = new CrossingCounter(_remainingCrossings);
        new MCIndexNoder(counter).ComputeNodes(
            patches.SelectMany(static patch => SegmentStringUtil.ExtractSegmentStrings(patch)).ToList());
        _remainingCrossings -= counter.Crossings;
        if (_remainingCrossings < 0)
        {
            throw Fes20ParseException.Reportable("Surface patches cross each other in more places than a filter supports.");
        }
    }

    private sealed class CrossingCounter(int limit) : ISegmentIntersector
    {
        private readonly RobustLineIntersector _intersector = new();

        public int Crossings { get; private set; }

        public bool IsDone => Crossings > limit;

        public void ProcessIntersections(ISegmentString e0, int segIndex0, ISegmentString e1, int segIndex1)
        {
            _intersector.ComputeIntersection(
                e0.Coordinates[segIndex0],
                e0.Coordinates[segIndex0 + 1],
                e1.Coordinates[segIndex1],
                e1.Coordinates[segIndex1 + 1]);
            if (_intersector.IsProper)
            {
                Crossings++;
            }
        }
    }
}
