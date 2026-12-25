// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Geometries;
using NetTopologySuite;
using NetTopologySuite.Geometries;

namespace Honua.Infrastructure.Helpers;

internal static class SpatialFilterHelpers
{
    private static readonly GeometryFactory _wgs84Factory = NtsGeometryServices.Instance.CreateGeometryFactory(srid: 4326);

    [ThreadStatic]
    private static GeometryWkbWriter? _wkbWriter;

    private static GeometryWkbWriter GetWkbWriter() => _wkbWriter ??= new GeometryWkbWriter();

    public static SpatialFilter CreateBboxSpatialFilter(
        double minX, double minY, double maxX, double maxY, int srid)
    {
        // Match NTS ToGeometry's clockwise ring. Leave split or degenerate extents to NTS.
        var wkb = minX < maxX && minY < maxY && double.IsFinite(maxX - minX) && double.IsFinite(maxY - minY)
            ? EnvelopeWkb.Polygon(BoundingBox.Create(minX, minY, maxX, maxY, srid), EnvelopeWkb.Winding.Clockwise)
            : CreateEnvelopeWkb(minX, minY, maxX, maxY, srid);
        return SpatialFilter.Create(
            wkb,
            SpatialRelationship.Intersects,
            srid,
            isSimpleEnvelope: minX <= maxX,
            allowEnvelopeOnly: minX <= maxX,
            envelopeMinX: minX <= maxX ? minX : null,
            envelopeMinY: minX <= maxX ? minY : null,
            envelopeMaxX: minX <= maxX ? maxX : null,
            envelopeMaxY: minX <= maxX ? maxY : null);
    }

    public static byte[] CreateEnvelopeWkb(double minX, double minY, double maxX, double maxY, int? srid = null)
    {
        var geometry = CreateEnvelopeGeometry(minX, minY, maxX, maxY, srid);
        return GetWkbWriter().Write(geometry);
    }

    private static Geometry CreateEnvelopeGeometry(double minX, double minY, double maxX, double maxY, int? srid = null)
    {
        if (BoundingBox.Create(minX, minY, maxX, maxY, srid).IsAntimeridianCrossing)
        {
            var eastHemisphere = CreateEnvelopePolygon(minX, minY, 180.0, maxY);
            var westHemisphere = CreateEnvelopePolygon(-180.0, minY, maxX, maxY);
            return _wgs84Factory.CreateMultiPolygon([eastHemisphere, westHemisphere]);
        }

        return _wgs84Factory.ToGeometry(new Envelope(minX, maxX, minY, maxY));
    }

    private static Polygon CreateEnvelopePolygon(double minX, double minY, double maxX, double maxY)
        => _wgs84Factory.CreatePolygon(
            [
                new Coordinate(minX, minY),
                new Coordinate(maxX, minY),
                new Coordinate(maxX, maxY),
                new Coordinate(minX, maxY),
                new Coordinate(minX, minY)
            ]);
}
