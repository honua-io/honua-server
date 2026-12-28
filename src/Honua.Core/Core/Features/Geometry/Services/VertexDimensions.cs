// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO;
using System.Text.Json;
using Honua.Core.Features.Infrastructure.Validation;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Features.Geometry.Services;

// A geometry whose vertices disagree on having a z value would be stored with NaN elevations,
// which no tile, export or reprojection can encode, so every entry path refuses it with one message.
public static class VertexDimensions
{
    public const string MixedZMessage =
        "The geometry mixes vertices with and without a z value. Give every vertex a z value, or none.";

    public static bool MixesZ(NetTopologySuite.Geometries.Geometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        var filter = new MixedZFilter();
        geometry.Apply(filter);
        return filter.WithZ > 0 && filter.WithoutZ > 0;
    }

    public static bool MixesZ(byte[] wkb)
    {
        ArgumentNullException.ThrowIfNull(wkb);
        try
        {
            BoundedGeometryNestingGuard.EnsureWkbNestingDepth(wkb, "WKB geometry");
            return MixesZ(new WKBReader().Read(wkb));
        }
        catch (Exception exception) when (exception is ParseException or ArgumentException or EndOfStreamException)
        {
            return false;
        }
    }

    public static bool HasMissingOrNonFiniteZ(byte[] wkb)
    {
        ArgumentNullException.ThrowIfNull(wkb);
        try
        {
            BoundedGeometryNestingGuard.EnsureWkbNestingDepth(wkb, "WKB geometry");
            var filter = new MissingOrNonFiniteZFilter();
            new WKBReader().Read(wkb).Apply(filter);
            return filter.FoundMissing;
        }
        catch (Exception exception) when (exception is ParseException or ArgumentException or EndOfStreamException)
        {
            return false;
        }
    }

    // GeoJSON positions are read before any library pads or truncates them to one dimension.
    public static bool MixesZ(JsonElement coordinates)
    {
        var positionsHaveZ = new HashSet<bool>();
        CollectPositionDimensions(coordinates, positionsHaveZ);
        return positionsHaveZ.Count > 1;
    }

    private static void CollectPositionDimensions(JsonElement element, HashSet<bool> hasZ)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var length = element.GetArrayLength();
        if (length > 0 && element[0].ValueKind == JsonValueKind.Number)
        {
            hasZ.Add(length > 2);
            return;
        }

        foreach (var child in element.EnumerateArray())
        {
            CollectPositionDimensions(child, hasZ);
        }
    }

    private sealed class MixedZFilter : ICoordinateSequenceFilter
    {
        public int WithZ { get; private set; }

        public int WithoutZ { get; private set; }

        public bool Done => WithZ > 0 && WithoutZ > 0;

        public bool GeometryChanged => false;

        public void Filter(CoordinateSequence seq, int i)
        {
            if (seq.HasZ && !double.IsNaN(seq.GetZ(i)))
            {
                WithZ++;
            }
            else
            {
                WithoutZ++;
            }
        }
    }

    private sealed class MissingOrNonFiniteZFilter : ICoordinateSequenceFilter
    {
        public bool FoundMissing { get; private set; }

        public bool Done => FoundMissing;

        public bool GeometryChanged => false;

        public void Filter(CoordinateSequence seq, int i)
        {
            if (!seq.HasZ || !double.IsFinite(seq.GetZ(i)))
            {
                FoundMissing = true;
            }
        }
    }
}
