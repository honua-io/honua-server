// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Geometries;

namespace Honua.Core.Geometries;

// Web Mercator covers longitude -180..180 and latitude ±85.0511°; projecting anything beyond that wraps a shape the
// long way round or sends it to hundreds of millions of metres. Before geographic geometry is projected to it, the
// parts beyond ±180° longitude are moved into range, edges crossing the antimeridian are cut there, and what lies
// beyond the latitude limit is clipped off. A geometry with nothing left inside the range cannot be stored.
public static class WebMercatorRange
{
    public const double MaxLatitude = 85.05112877980659;
    private const double HalfTurn = 180;
    private const double FullTurn = 360;
    private const double Pole = 90;

    public static bool Applies(int sourceSrid, int targetSrid)
        => GeographicSridClassifier.IsGeographicSrid(sourceSrid) && SpatialReferenceExtensions.IsWebMercatorSrid(targetSrid);

    // Returns the geometry itself when it is already in range, otherwise the fitted geometry, which may be empty.
    public static Geometry Fit(Geometry geometry) => Fitted(geometry, AntimeridianCutter.Cut, cutAntimeridian: true);

    // For sources whose edges are straight Cartesian segments: no edge is read as the short way across the antimeridian.
    public static Geometry FitPlanar(Geometry geometry) => Fitted(geometry, KeepEdges, cutAntimeridian: false);

    private static Geometry KeepEdges(Geometry geometry) => geometry;

    private static Geometry Fitted(Geometry geometry, Func<Geometry, Geometry> cutAtSeam, bool cutAntimeridian)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        if (geometry.IsEmpty
            || (InRange(geometry.EnvelopeInternal)
                && (!cutAntimeridian || !AntimeridianCutter.CrossesAntimeridian(geometry))))
        {
            return geometry;
        }

        if (geometry.OgcGeometryType == OgcGeometryType.GeometryCollection)
        {
            return FitMembers((GeometryCollection)geometry, cutAtSeam, cutAntimeridian);
        }

        var (hasZ, hasM) = AntimeridianCutter.DetectOrdinates(geometry);
        var axes = (hasZ ? OrdinateAxes.Z : OrdinateAxes.None) | (hasM ? OrdinateAxes.M : OrdinateAxes.None);
        var wrapped = Wrapped(geometry, hasZ, hasM);
        wrapped.SRID = geometry.SRID;
        var cut = cutAtSeam(wrapped);
        Geometry fitted;
        if (InRange(cut.EnvelopeInternal))
        {
            fitted = cut;
        }
        else
        {
            var latitudeRange = Box(geometry.Factory, 0, MaxLatitude);
            fitted = SameDimension(cut.Intersection(latitudeRange), geometry.Dimension);
            if (axes != OrdinateAxes.None)
            {
                fitted = AntimeridianCutter.RestoreOrdinates(fitted, cut, axes);
            }
        }

        fitted.SRID = geometry.SRID;
        return fitted;
    }

    private static bool InRange(Envelope envelope)
        => envelope.MinX >= -HalfTurn && envelope.MaxX <= HalfTurn && envelope.MinY >= -MaxLatitude && envelope.MaxY <= MaxLatitude;

    private static Geometry FitMembers(GeometryCollection collection, Func<Geometry, Geometry> cutAtSeam, bool cutAntimeridian)
    {
        var members = Enumerable.Range(0, collection.NumGeometries).Select(index =>
        {
            var member = collection.GetGeometryN(index).Copy();
            member.SRID = collection.SRID;
            return Fitted(member, cutAtSeam, cutAntimeridian);
        }).Where(member => !member.IsEmpty);
        var fitted = collection.Factory.BuildGeometry([.. members]);
        fitted.SRID = collection.SRID;
        return fitted;
    }

    private static Geometry Wrapped(Geometry geometry, bool hasZ, bool hasM)
    {
        var envelope = geometry.EnvelopeInternal;
        if (envelope.MinX >= -HalfTurn && envelope.MaxX <= HalfTurn)
        {
            return geometry.Copy();
        }

        var axes = (hasZ ? OrdinateAxes.Z : OrdinateAxes.None) | (hasM ? OrdinateAxes.M : OrdinateAxes.None);
        var parts = new List<Geometry>();
        for (var turn = -1; turn <= 1; turn++)
        {
            var clipped = geometry.Intersection(Box(geometry.Factory, turn, Pole));
            if (clipped.IsEmpty) continue;
            if (axes != OrdinateAxes.None) clipped = AntimeridianCutter.RestoreOrdinates(clipped, geometry, axes);

            foreach (var part in Components(clipped))
            {
                if (turn == 0 || BeyondSeam(part, turn))
                {
                    parts.Add(Shifted(part, turn));
                }
            }
        }

        var combined = geometry.Factory.BuildGeometry(parts);
        var unioned = combined.Union();
        return axes != OrdinateAxes.None && !unioned.IsEmpty
            ? AntimeridianCutter.RestoreOrdinates(unioned, combined, axes)
            : unioned;
    }

    private static IEnumerable<Geometry> Components(Geometry geometry)
        => Enumerable.Range(0, geometry.NumGeometries).Select(geometry.GetGeometryN).Where(part => !part.IsEmpty);

    // A part lying on the seam itself also falls in the central band; only parts reaching past it are moved.
    private static bool BeyondSeam(Geometry part, int turn)
        => turn > 0 ? part.EnvelopeInternal.MaxX > HalfTurn : part.EnvelopeInternal.MinX < -HalfTurn;

    private static Geometry Shifted(Geometry part, int turn)
    {
        var shifted = part.Copy();
        shifted.Apply(new CoordinateShift(-turn * FullTurn));
        return shifted;
    }

    private static Polygon Box(GeometryFactory factory, int turn, double latitude)
    {
        var west = (turn * FullTurn) - HalfTurn;
        var east = (turn * FullTurn) + HalfTurn;
        return factory.CreatePolygon([new(west, -latitude), new(east, -latitude), new(east, latitude), new(west, latitude), new(west, -latitude)]);
    }

    private static Geometry SameDimension(Geometry geometry, Dimension dimension)
    {
        var parts = Components(geometry).Where(part => part.Dimension == dimension).ToArray();
        return parts.Length == geometry.NumGeometries ? geometry : geometry.Factory.BuildGeometry(parts);
    }

    private sealed class CoordinateShift(double deltaX) : ICoordinateSequenceFilter
    {
        public bool Done => false;

        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence seq, int i) => seq.SetX(i, seq.GetX(i) + deltaX);
    }
}
