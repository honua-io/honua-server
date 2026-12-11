// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Features.Infrastructure.Crs;

public sealed record GeometryCoordinateTransform(ICoordinateTransformService Service, int FromSrid, int ToSrid)
{
    public async Task<bool> TryTransformAsync(NtsGeometry geometry, CancellationToken cancellationToken)
    {
        if (FromSrid == ToSrid)
        {
            SetGeometrySridRecursive(geometry, ToSrid);
            return true;
        }

        return geometry switch
        {
            Point point => await TryTransformSequenceAsync(point, point.CoordinateSequence, cancellationToken).ConfigureAwait(false),
            LineString line => await TryTransformSequenceAsync(line, line.CoordinateSequence, cancellationToken).ConfigureAwait(false),
            Polygon polygon => await TryTransformPartsAsync(polygon, [polygon.ExteriorRing, .. polygon.InteriorRings], cancellationToken).ConfigureAwait(false),
            GeometryCollection collection => await TryTransformPartsAsync(collection, collection.Geometries, cancellationToken).ConfigureAwait(false),
            _ => false,
        };
    }

    private async Task<bool> TryTransformPartsAsync(NtsGeometry parent, IEnumerable<NtsGeometry> parts, CancellationToken cancellationToken)
    {
        foreach (var part in parts)
        {
            if (!await TryTransformAsync(part, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }

        MarkTransformed(parent);
        return true;
    }

    // One batched call: the PostGIS-backed service would otherwise make a round trip per vertex.
    private async Task<bool> TryTransformSequenceAsync(NtsGeometry geometry, CoordinateSequence sequence, CancellationToken cancellationToken)
    {
        var xs = new double[sequence.Count];
        var ys = new double[sequence.Count];
        for (var index = 0; index < sequence.Count; index++)
        {
            xs[index] = sequence.GetX(index);
            ys[index] = sequence.GetY(index);
        }

        if (sequence.Count > 0 &&
            !await Service.TransformPointsAsync(xs, ys, FromSrid, ToSrid, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        for (var index = 0; index < sequence.Count; index++)
        {
            sequence.SetX(index, xs[index]);
            sequence.SetY(index, ys[index]);
        }

        MarkTransformed(geometry);
        return true;
    }

    private void MarkTransformed(NtsGeometry geometry)
    {
        geometry.SRID = ToSrid;
        geometry.GeometryChanged();
    }

    private static void SetGeometrySridRecursive(NtsGeometry geometry, int srid)
    {
        geometry.SRID = srid;
        if (geometry is GeometryCollection geometryCollection)
        {
            foreach (NtsGeometry child in geometryCollection.Geometries)
            {
                SetGeometrySridRecursive(child, srid);
            }
        }
    }
}
