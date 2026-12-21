// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;

namespace Honua.Geoprocessing.Execution;

// The ground length of a degree of longitude shrinks towards the poles, so one planar scale only fits a narrow range of latitudes.
internal static class LatitudeBands
{
    private const double MaxLongitudeScaleRatio = 1.02;

    // Poleward of this the scale changes so fast that bands would become slivers, so the rest stays one band.
    private const double PolarLatitude = 85.0;

    internal static List<Geometry> Split(Geometry geometry)
    {
        if (HasUniformLongitudeScale(geometry.EnvelopeInternal))
        {
            return [geometry];
        }

        var bands = new List<Geometry>();
        var pending = new Stack<List<Geometry>>([[.. OverlayExecutorSupport.AtomicParts(geometry)]]);
        while (pending.TryPop(out var parts))
        {
            var envelope = new Envelope();
            parts.ForEach(part => envelope.ExpandToInclude(part.EnvelopeInternal));
            if (HasUniformLongitudeScale(envelope))
            {
                bands.Add(geometry.Factory.BuildGeometry(parts));
                continue;
            }

            var middle = (ClampToBanded(envelope.MinY) + ClampToBanded(envelope.MaxY)) / 2.0;
            pending.Push(Within(parts, new Envelope(envelope.MinX - 1.0, envelope.MaxX + 1.0, envelope.MinY - 1.0, middle)));
            pending.Push(Within(parts, new Envelope(envelope.MinX - 1.0, envelope.MaxX + 1.0, middle, envelope.MaxY + 1.0)));
        }

        return bands;
    }

    private static bool HasUniformLongitudeScale(Envelope envelope)
    {
        if (envelope.IsNull)
        {
            return true;
        }

        var south = ClampToBanded(envelope.MinY);
        var north = ClampToBanded(envelope.MaxY);
        var widest = south <= 0.0 && north >= 0.0 ? 1.0 : Math.Max(LongitudeScale(south), LongitudeScale(north));
        return widest <= MaxLongitudeScaleRatio * Math.Min(LongitudeScale(south), LongitudeScale(north));
    }

    private static List<Geometry> Within(List<Geometry> parts, Envelope window)
    {
        var kept = new List<Geometry>();
        foreach (var part in parts)
        {
            if (window.Contains(part.EnvelopeInternal))
            {
                kept.Add(part);
            }
            else if (window.Intersects(part.EnvelopeInternal))
            {
                kept.AddRange(CutTo(part, window));
            }
        }

        return kept;
    }

    private static IEnumerable<Geometry> CutTo(Geometry part, Envelope window)
    {
        var valid = part.IsValid ? part : GeometryFixer.Fix(part);
        return OverlayExecutorSupport.AtomicParts(valid)
            .Select(piece => piece.Intersection(part.Factory.ToGeometry(window)))
            .SelectMany(OverlayExecutorSupport.AtomicParts)
            .Where(piece => !piece.IsEmpty);
    }

    private static double ClampToBanded(double latitude) => Math.Clamp(latitude, -PolarLatitude, PolarLatitude);

    private static double LongitudeScale(double latitude) => Math.Cos(latitude * GeodesicGeometryOperations.DegreesToRadians);
}
