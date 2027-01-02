// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Features.FileImport.Services;

internal static partial class GmlFormatReader
{
    private static async Task<MultiPoint?> ParseMultiPointAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        if (reader.IsEmptyElement)
        {
            return null;
        }

        var elementLocalName = reader.LocalName;
        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, context.InheritedSrs);
        int? srid = srs.Srid;
        var points = new List<Point>();

        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement &&
                reader.LocalName == elementLocalName &&
                reader.Depth == depth)
            {
                break;
            }

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Point")
            {
                var point = await ParsePointAsync(context with { InheritedSrs = srs }, cancellationToken);
                if (point != null)
                {
                    points.Add(point);
                }
            }
        }

        if (points.Count == 0)
        {
            return null;
        }

        var multiPoint = context.Factory.CreateMultiPoint(points.ToArray());
        if (srid.HasValue)
        {
            multiPoint.SRID = srid.Value;
        }

        return multiPoint;
    }

    private static async Task<MultiLineString?> ParseMultiLineStringAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        if (reader.IsEmptyElement)
        {
            return null;
        }

        var elementLocalName = reader.LocalName;
        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, context.InheritedSrs);
        int? srid = srs.Srid;
        var lines = new List<LineString>();

        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement &&
                reader.LocalName == elementLocalName &&
                reader.Depth == depth)
            {
                break;
            }

            if (reader.NodeType == XmlNodeType.Element)
            {
                await AddMultiLineMemberAsync(context with { InheritedSrs = srs }, lines, cancellationToken);
            }
        }

        if (lines.Count == 0)
        {
            return null;
        }

        var multiLine = context.Factory.CreateMultiLineString(lines.ToArray());
        if (srid.HasValue)
        {
            multiLine.SRID = srid.Value;
        }

        return multiLine;
    }

    private static async Task AddMultiLineMemberAsync(
        GmlGeometryContext context,
        List<LineString> lines,
        CancellationToken cancellationToken)
    {
        var localName = context.Reader.LocalName;
        if (IsUnsupportedAggregateGeometry(localName))
        {
            throw CreateUnsupportedAggregateException(localName);
        }

        if (localName is "LineString" or "Curve")
        {
            lines.Add(await ParseLineStringAsync(context, cancellationToken));
        }
        else if (localName == "OrientableCurve")
        {
            lines.AddRange(LineStringsOf(await ParseOrientableCurveAsync(context, cancellationToken)));
        }
        else if (localName is "CompositeCurve" or "MultiCurve" or "MultiLineString")
        {
            var nested = await ParseMultiLineStringAsync(context, cancellationToken)
                ?? throw new UnreadableGeometryException($"the {localName} element is empty");
            lines.AddRange(LineStringsOf(nested));
        }
    }

    private static async Task<MultiPolygon?> ParseMultiPolygonAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        if (reader.IsEmptyElement)
        {
            return null;
        }

        var elementLocalName = reader.LocalName;
        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, context.InheritedSrs);
        int? srid = srs.Srid;
        var polygons = new List<Polygon>();

        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement &&
                reader.LocalName == elementLocalName &&
                reader.Depth == depth)
            {
                break;
            }

            if (reader.NodeType == XmlNodeType.Element)
            {
                await AddMultiPolygonMemberAsync(context with { InheritedSrs = srs }, polygons, cancellationToken);
            }
        }

        if (polygons.Count == 0)
        {
            return null;
        }

        var multiPolygon = context.Factory.CreateMultiPolygon(polygons.ToArray());
        if (srid.HasValue)
        {
            multiPolygon.SRID = srid.Value;
        }

        return multiPolygon;
    }

    private static async Task AddMultiPolygonMemberAsync(
        GmlGeometryContext context,
        List<Polygon> polygons,
        CancellationToken cancellationToken)
    {
        var localName = context.Reader.LocalName;
        if (IsUnsupportedAggregateGeometry(localName))
        {
            throw CreateUnsupportedAggregateException(localName);
        }

        if (localName == "Surface")
        {
            polygons.AddRange(PolygonsOf(await ParseSurfaceAsync(context, cancellationToken)));
        }
        else if (localName == "Polygon")
        {
            polygons.Add(await ParsePolygonAsync(context, cancellationToken));
        }
        else if (localName == "OrientableSurface")
        {
            polygons.AddRange(PolygonsOf(await ParseOrientableSurfaceAsync(context, cancellationToken)));
        }
        else if (localName is "CompositeSurface" or "MultiSurface" or "MultiPolygon")
        {
            var nested = await ParseMultiPolygonAsync(context, cancellationToken)
                ?? throw new UnreadableGeometryException($"the {localName} element is empty");
            polygons.AddRange(PolygonsOf(nested));
        }
    }

    private static async Task<GeometryCollection?> ParseGeometryCollectionAsync(
        GmlGeometryContext context,
        int collectionDepth,
        CancellationToken cancellationToken)
    {
        if (collectionDepth > MaxGeometryCollectionDepth)
        {
            throw new InvalidDataException(
                $"GML geometry collection nesting depth exceeds the maximum of {MaxGeometryCollectionDepth}.");
        }

        var reader = context.Reader;
        if (reader.IsEmptyElement)
        {
            return null;
        }

        var elementLocalName = reader.LocalName;
        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, context.InheritedSrs);
        var memberContext = context with { InheritedSrs = srs };
        var geometries = new List<NtsGeometry>();

        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement &&
                reader.LocalName == elementLocalName &&
                reader.Depth == depth)
            {
                break;
            }

            var geom = await TryParseCollectionMemberAsync(memberContext, collectionDepth + 1, cancellationToken);
            if (geom != null)
            {
                geometries.Add(geom);
            }
        }

        return BuildGeometryCollection(context.Factory, geometries, srs.Srid);
    }

    private static Task<NtsGeometry?> TryParseCollectionMemberAsync(
        GmlGeometryContext context,
        int nextDepth,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        if (reader.NodeType != XmlNodeType.Element || !IsCollectionGeometryMember(reader))
        {
            return Task.FromResult<NtsGeometry?>(null);
        }

        return TryParseGeometryAsync(context, nextDepth, cancellationToken);
    }

    private static bool IsCollectionGeometryMember(XmlReader reader)
        => IsGmlNamespace(reader.NamespaceURI) || IsGeometryElement(reader.LocalName);

    private static bool IsGeometryElement(string localName)
        => localName is "Point" or "LineString" or "Curve" or "Polygon" or "Surface"
            or "OrientableSurface" or "OrientableCurve"
            or "MultiPoint" or "MultiLineString" or "MultiCurve" or "CompositeCurve"
            or "MultiPolygon" or "MultiSurface" or "CompositeSurface"
            or "MultiGeometry" or "GeometryCollection"
            or "LinearRing";

    private static GeometryCollection? BuildGeometryCollection(
        GeometryFactory factory,
        List<NtsGeometry> geometries,
        int? srid)
    {
        if (geometries.Count == 0)
        {
            return null;
        }

        var collection = factory.CreateGeometryCollection(geometries.ToArray());
        if (srid.HasValue)
        {
            collection.SRID = srid.Value;
        }

        return collection;
    }
}
