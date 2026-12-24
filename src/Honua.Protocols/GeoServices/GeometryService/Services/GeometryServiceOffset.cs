// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Protocols.GeoServices.GeometryService.Models;
using NetTopologySuite.Geometries;
using NetTopologySuite.Operation.Buffer;
using NtsBufferParameters = NetTopologySuite.Operation.Buffer.BufferParameters;

namespace Honua.Protocols.GeoServices.GeometryService.Services;

// Both offsets are drawn by buffering, which nodes curves that can cross far more often than the
// input does; the buffer is counted against the overlay budget as it nodes them.
// A positive distance offsets to the right of each curve. Polygon shells run clockwise, so the
// right side of a polygon is its inside and a positive distance shrinks it. OffsetCurve puts a
// positive distance on the left of a line, so both branches negate the distance.
internal static class GeometryServiceOffset
{
    // bevelRatio does not apply to mitred corners: they are drawn up to this many distances out.
    private const double MitreLimit = 10d;

    public static Geometry Draw(Geometry geometry, JoinStyle joinStyle, OffsetParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        ArgumentNullException.ThrowIfNull(parameters);

        var distance = parameters.OffsetDistance;
        var quadrantSegments = NtsBufferParameters.DefaultQuadrantSegments;
        var bufferParameters = new NtsBufferParameters(quadrantSegments, EndCapStyle.Round, joinStyle, MitreLimit);
        if (geometry is IPolygonal)
        {
            return parameters.OverlayBudget.Buffer(geometry, -distance, bufferParameters);
        }

        // OffsetCurve buffers the line by the distance and keeps the side of the outline it needs;
        // the same buffer is built under the budget first.
        for (var part = 0; part < geometry.NumGeometries; part++)
        {
            // OffsetCurve buffers each part of a polyline on its own.
            parameters.OverlayBudget.Buffer(geometry.GetGeometryN(part), Math.Abs(distance), bufferParameters);
        }

        return OffsetCurve.GetCurve(geometry, -distance, quadrantSegments, joinStyle, MitreLimit);
    }
}
