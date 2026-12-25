// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Features.FileImport.Services;

// Repair splits a boundary at every place it crosses itself and builds a face for each piece, so its cost grows
// faster than the number of crossings.
internal static class ImportGeometryRepair
{
    internal const int MaxCrossings = 10_000;

    // Finding the crossings compares the segments whose envelopes overlap.
    private const long MaxComparedSegmentPairs = 20_000_000;

    // Null when the geometry may be repaired.
    public static string? LimitReason(NtsGeometry geometry)
    {
        IReadOnlyList<NtsGeometry> input = [geometry];
        var withinLimits = OverlayCandidatePairs.Count(input, MaxComparedSegmentPairs) <= MaxComparedSegmentPairs
            && OverlayCandidatePairs.CountCrossings(input, MaxCrossings) <= MaxCrossings;
        return withinLimits
            ? null
            : string.Create(
                CultureInfo.InvariantCulture,
                $"Geometry is too complex to repair: its boundary crosses or overlaps itself in more places than the import limit ({MaxCrossings:N0} crossings).");
    }
}
