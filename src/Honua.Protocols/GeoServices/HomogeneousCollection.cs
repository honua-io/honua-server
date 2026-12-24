// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;

namespace Honua.Protocols.GeoServices;

internal static class HomogeneousCollection
{
    // Members of one dimension, single or multipart, make a multipoint, polyline or polygon.
    // Anything else, such as points with lines, comes back unchanged.
    public static Geometry Collapse(Geometry geometry)
    {
        if (geometry is not GeometryCollection collection || geometry is MultiPoint or MultiLineString or MultiPolygon)
        {
            return geometry;
        }

        var members = collection.Geometries
            .SelectMany(static member => member is MultiPoint or MultiLineString or MultiPolygon
                ? ((GeometryCollection)member).Geometries
                : [member])
            .ToArray();
        if (members.Length == 0)
        {
            return geometry;
        }

        return members[0] switch
        {
            Point when members.All(static member => member is Point)
                => geometry.Factory.CreateMultiPoint([.. members.Cast<Point>()]),
            LineString when members.All(static member => member is LineString)
                => geometry.Factory.CreateMultiLineString([.. members.Cast<LineString>()]),
            Polygon when members.All(static member => member is Polygon)
                => geometry.Factory.CreateMultiPolygon([.. members.Cast<Polygon>()]),
            _ => geometry
        };
    }
}
