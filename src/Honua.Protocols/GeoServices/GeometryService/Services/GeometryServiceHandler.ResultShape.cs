// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Protocols.GeoServices.GeometryService.Models;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Protocols.GeoServices.GeometryService.Services;

internal sealed partial class GeometryServiceHandler
{
    // GeometryType names the response's geometries; Dimension is the dimension each result is
    // kept at, with lower-dimension results returned as empty geometries.
    private readonly record struct ResultShape(string? GeometryType, int Dimension);

    // An intersection is no larger in dimension than either input, so a polygon cut by a
    // polyline returns paths, and polygons that only touch return an empty polygon. A
    // difference keeps what is left of the input, so it keeps the input's type.
    private static ResultShape OverlayResultShape(string operationName, string? inputGeometryType, Geometry operatorGeometry)
    {
        var inputDimension = TargetDimensionFor(inputGeometryType);
        var operatorDimension = (int)operatorGeometry.Dimension;
        if (operationName == DifferenceOperationName || operatorDimension >= inputDimension)
        {
            return new ResultShape(inputGeometryType, inputDimension);
        }

        var loweredType = operatorDimension switch
        {
            1 => "esriGeometryPolyline",
            0 => operatorGeometry is Point ? "esriGeometryPoint" : "esriGeometryMultipoint",
            _ => inputGeometryType
        };
        return new ResultShape(loweredType, operatorDimension);
    }

    private GeometryServiceResponse ConvertToResponse(List<byte[]> wkbs, int srid, string? geometryType)
        => ConvertToResponse(wkbs, srid, new ResultShape(geometryType, TargetDimensionFor(geometryType)));

    private GeometryServiceResponse ConvertToResponse(List<byte[]> wkbs, int srid, ResultShape shape)
    {
        var geometryElements = new JsonElement[wkbs.Count];

        for (var i = 0; i < wkbs.Count; i++)
        {
            geometryElements[i] = ConvertResultWkbToElement(wkbs[i], srid, shape);
        }

        return new GeometryServiceResponse
        {
            GeometryType = shape.GeometryType,
            SpatialReference = new GeometryServiceSpatialReference { Wkid = srid, LatestWkid = srid },
            Geometries = geometryElements
        };
    }

    private JsonElement ConvertResultWkbToElement(byte[] wkb, int srid, ResultShape shape)
    {
        var geometry = ReadResultGeometry(wkb);
        if (geometry is null || geometry.IsEmpty || (int)geometry.Dimension < shape.Dimension)
        {
            return CreateEmptyGeometryElement(shape.GeometryType, srid);
        }

        var shaped = FitToShape(geometry, shape);
        if (shaped is null || shaped.IsEmpty)
        {
            return CreateEmptyGeometryElement(shape.GeometryType, srid);
        }

        var shapedWkb = ReferenceEquals(shaped, geometry) ? wkb : new WKBWriter().Write(shaped);
        return _geometryConverter.ConvertWkbToGeoServicesGeometry(shapedWkb, srid);
    }

    // Unreadable or absent WKB reads as no geometry, which the response carries as an empty one.
    private static Geometry? ReadResultGeometry(byte[] wkb)
    {
        if (wkb is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            return new WKBReader().Read(wkb);
        }
        catch (Exception ex) when (ex is ParseException or FormatException)
        {
            return null;
        }
    }

    private static Geometry? FitToShape(Geometry geometry, ResultShape shape)
        => geometry switch
        {
            Point point when NormalizeGeometryType(shape.GeometryType) == "esriGeometryMultipoint"
                => point.Factory.CreateMultiPoint([point]),
            GeometryCollection and not (MultiPoint or MultiLineString or MultiPolygon)
                => ReduceMixedCollection(geometry, shape.Dimension),
            _ => geometry
        };
}
