// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Rendering;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;

namespace Honua.Geoprocessing.Execution;

// In-process reprojection for the pairs ManagedReprojectFastPath accepts (identity, Web Mercator
// aliases, WGS 84 <-> Web Mercator). Callers check the pair first; datum shifts need the native worker.
internal static class ManagedGeometryReprojection
{
    public static Geometry Reproject(Geometry geometry, int fromSrid, int toSrid)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        var projected = geometry.IsEmpty || ManagedReprojectFastPath.IsPassthrough(fromSrid, toSrid)
            ? geometry.Copy()
            : new GeometryEditor(geometry.Factory).Edit(geometry, new SridCoordinateOperation(fromSrid, toSrid));
        projected.SRID = toSrid;
        return projected;
    }

    // Named distinctly from the NTS base type (GeometryEditor.CoordinateOperation) it
    // overrides so the two are never ambiguous at a glance.
    private sealed class SridCoordinateOperation(int fromSrid, int toSrid) : GeometryEditor.CoordinateOperation
    {
        public override Coordinate[] Edit(Coordinate[] coordinates, Geometry geometry)
        {
            ArgumentNullException.ThrowIfNull(coordinates);
            var transformed = new Coordinate[coordinates.Length];
            for (var i = 0; i < coordinates.Length; i++)
            {
                var original = coordinates[i];
                var (x, y) = CoordinateTransformer.TransformPoint(original.X, original.Y, fromSrid, toSrid);

                // Copy the source coordinate to preserve its runtime dimension
                // (CoordinateZ / CoordinateM / CoordinateZM) and only overwrite the
                // horizontal ordinates; rebuilding a bare Coordinate would silently
                // drop Z/M through the transformed sequence.
                var projected = original.Copy();
                projected.X = x;
                projected.Y = y;
                transformed[i] = projected;
            }

            return transformed;
        }
    }
}
