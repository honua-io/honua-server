// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using Honua.Core.Geometries;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Union;

namespace Honua.Core.Queries.Filters.Fes20;

// Patches share their borders, which a multipolygon may not, so they are merged into one area.
// Crossing patches make a merge expensive, so all merges of one XML document share a budget of
// segment pairs that could cross.
internal sealed class SurfacePatchMerger
{
    internal const long MaxCandidatePairsPerDocument = 100_000;

    private long _remainingPairs = MaxCandidatePairsPerDocument;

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

        return UnaryUnionOp.Union(patches, geometryFactory);
    }
}
