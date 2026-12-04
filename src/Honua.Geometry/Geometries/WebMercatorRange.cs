// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Geometries;

namespace Honua.Core.Geometries;

// Web Mercator covers longitude -180..180 and latitude ±85.0511°; projecting anything beyond that wraps a shape the
// long way round or sends it to hundreds of millions of metres. Before geographic geometry is projected to it, the
// parts beyond ±180° longitude are split at the antimeridian and moved into range, and what lies beyond the
// latitude limit is clipped off. A geometry with nothing left inside the range cannot be stored.
public static class WebMercatorRange
{
    public const double MaxLatitude = 85.05112877980659;
    private const double HalfTurn = 180;
    private const double FullTurn = 360;

    public static bool Applies(int sourceSrid, int targetSrid)
        => GeographicSridClassifier.IsGeographicSrid(sourceSrid) && SpatialReferenceExtensions.IsWebMercatorSrid(targetSrid);

    // Returns the geometry itself when it is already in range, otherwise the fitted geometry, which may be empty.
    public static Geometry Fit(Geometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        var envelope = geometry.EnvelopeInternal;
        if (geometry.IsEmpty || (envelope.MinX >= -HalfTurn && envelope.MaxX <= HalfTurn
            && envelope.MinY >= -MaxLatitude && envelope.MaxY <= MaxLatitude))
        {
            return geometry;
        }

        var range = Band(geometry.Factory, 0);
        var fitted = SameDimension(Wrapped(geometry).Intersection(range), geometry.Dimension);
        fitted.SRID = geometry.SRID;
        return fitted;
    }

    private static Geometry Wrapped(Geometry geometry)
    {
        var envelope = geometry.EnvelopeInternal;
        if (envelope.MinX >= -HalfTurn && envelope.MaxX <= HalfTurn)
        {
            return geometry;
        }

        var turns = Enumerable.Range(-1, 3).Select(turn => Shifted(geometry.Intersection(Band(geometry.Factory, turn)), turn));
        return geometry.Factory.BuildGeometry([.. turns.Where(part => !part.IsEmpty)]).Union();
    }

    private static Geometry Shifted(Geometry part, int turn)
    {
        var shifted = part.Copy();
        shifted.Apply(new CoordinateShift(-turn * FullTurn));
        return shifted;
    }

    private static Polygon Band(GeometryFactory factory, int turn)
    {
        var west = (turn * FullTurn) - HalfTurn;
        var east = (turn * FullTurn) + HalfTurn;
        var south = turn == 0 ? -MaxLatitude : -90;
        var north = turn == 0 ? MaxLatitude : 90;
        return factory.CreatePolygon([new(west, south), new(east, south), new(east, north), new(west, north), new(west, south)]);
    }

    private static Geometry SameDimension(Geometry geometry, Dimension dimension)
    {
        var parts = Enumerable.Range(0, geometry.NumGeometries)
            .Select(geometry.GetGeometryN)
            .Where(part => part.Dimension == dimension && !part.IsEmpty)
            .ToArray();
        return parts.Length == geometry.NumGeometries ? geometry : geometry.Factory.BuildGeometry(parts);
    }

    private sealed class CoordinateShift(double deltaX) : ICoordinateSequenceFilter
    {
        public bool Done => false;

        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence seq, int i) => seq.SetX(i, seq.GetX(i) + deltaX);
    }
}
