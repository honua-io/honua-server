// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Features.FileImport.Services;

// Limits the crossings and the segment comparisons of a geometry that repair takes.
internal static class ImportGeometryRepair
{
    internal const int MaxCrossings = 10_000;

    // Finding the crossings compares the segments whose envelopes overlap.
    internal const long MaxComparedSegmentPairs = 20_000_000;

    // Null when the geometry may be repaired.
    public static string? LimitReason(NtsGeometry geometry)
    {
        IReadOnlyList<NtsGeometry> input = [geometry];
        if (OverlayCandidatePairs.Count(input, MaxComparedSegmentPairs) > MaxComparedSegmentPairs)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"Geometry is too complex to repair: finding where its boundary crosses itself takes more segment comparisons than the import limit ({MaxComparedSegmentPairs:N0} comparisons).");
        }

        return OverlayCandidatePairs.CountCrossings(input, MaxCrossings) > MaxCrossings
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"Geometry is too complex to repair: its boundary crosses or overlaps itself in more places than the import limit ({MaxCrossings:N0} crossings).")
            : null;
    }
}
