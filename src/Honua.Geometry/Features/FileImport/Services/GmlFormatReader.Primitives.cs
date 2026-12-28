// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Features.FileImport.Services;

internal static partial class GmlFormatReader
{
    // -----------------------------------------------------------------------
    // Geometry parsers
    // -----------------------------------------------------------------------

    private static async Task<GmlCoordinatePayload?> ReadGeometryCoordinatesAsync(
        XmlReader reader,
        GmlCoordinateQuery query,
        CancellationToken cancellationToken)
    {
        if (reader.IsEmptyElement)
        {
            return null;
        }

        var elementLocalName = reader.LocalName;
        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, query.InheritedSrs);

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

            if (reader.NodeType == XmlNodeType.Element &&
                (reader.LocalName == query.PrimaryTag || reader.LocalName == "coordinates"))
            {
                var posDimension = ParseSrsDimension(reader.GetAttribute("srsDimension") ?? reader.GetAttribute("dimension")) ?? srs.SrsDimension;
                var coords = await BoundedXmlCoordinateTextReader.ReadCoordinateTextAsync(reader, FormatLabel, cancellationToken);
                return new GmlCoordinatePayload(coords, posDimension, srs);
            }
        }

        return null;
    }

    private static async Task<Point?> ParsePointAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        var payload = await ReadGeometryCoordinatesAsync(reader, new GmlCoordinateQuery(context.InheritedSrs, "pos"), cancellationToken)
            ?? throw new UnreadableGeometryException("the Point has no position");
        EnsureRoomForPositions(context.Budget, payload.Text);
        context.Budget.AddVertices(1);
        var coordinate = ParsePos(payload.Text, payload.Dimension)
            ?? throw new UnreadableGeometryException("the position is not a list of numbers");

        if (payload.ElementSrs.SwapAxes)
        {
            SwapXy(coordinate);
        }

        var point = context.Factory.CreatePoint(coordinate);
        if (payload.ElementSrs.Srid is { } srid)
        {
            point.SRID = srid;
        }

        return point;
    }

    private static async Task<LineString> ParseLineStringAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var (coordinates, elementSrs) = await ReadLinePositionsAsync(context, cancellationToken);
        if (coordinates.Length < 2)
        {
            throw new UnreadableGeometryException("the line has fewer than 2 positions");
        }

        var line = context.Factory.CreateLineString(coordinates);
        if (elementSrs.Srid is { } srid)
        {
            line.SRID = srid;
        }

        return line;
    }

    private static async Task<LinearRing> ParseLinearRingAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        context.Budget.AddRing();
        var (coordinates, elementSrs) = await ReadLinePositionsAsync(context, cancellationToken);
        coordinates = EnsureClosedRing(coordinates);
        if (coordinates.Length < 4)
        {
            throw new UnreadableGeometryException("a ring has fewer than 3 distinct positions");
        }

        var ring = context.Factory.CreateLinearRing(coordinates);
        if (elementSrs.Srid is { } srid)
        {
            ring.SRID = srid;
        }

        return ring;
    }

    private static async Task<Polygon> ParsePolygonAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        if (reader.IsEmptyElement)
        {
            throw new UnreadableGeometryException($"the {reader.LocalName} element is empty");
        }

        var elementLocalName = reader.LocalName;
        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, context.InheritedSrs);
        int? srid = srs.Srid;
        LinearRing? outerRing = null;
        var innerRings = new List<LinearRing>();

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

            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            // GML 2: <outerBoundaryIs>/<innerBoundaryIs> containing <LinearRing>
            // GML 3: <exterior>/<interior> containing <LinearRing>
            if (reader.LocalName is "outerBoundaryIs" or "exterior")
            {
                outerRing = await ParseRingMemberAsync(context with { InheritedSrs = srs }, cancellationToken);
            }
            else if (reader.LocalName is "innerBoundaryIs" or "interior")
            {
                innerRings.Add(await ParseRingMemberAsync(context with { InheritedSrs = srs }, cancellationToken));
            }
            else if (reader.LocalName == "LinearRing")
            {
                // GML 2 may nest LinearRing directly under Polygon
                var ring = await ParseLinearRingAsync(context with { InheritedSrs = srs }, cancellationToken);
                outerRing ??= ring;
            }
        }

        if (outerRing == null)
        {
            throw new UnreadableGeometryException($"the {elementLocalName} has no exterior ring");
        }

        var polygon = context.Factory.CreatePolygon(outerRing, innerRings.Count > 0 ? innerRings.ToArray() : null);
        if (srid.HasValue)
        {
            polygon.SRID = srid.Value;
        }

        return polygon;
    }

    private static async Task<LinearRing> ParseRingMemberAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        var memberLocalName = reader.LocalName;
        if (reader.IsEmptyElement)
        {
            throw new UnreadableGeometryException($"the {memberLocalName} element is empty");
        }

        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, context.InheritedSrs);

        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement &&
                reader.LocalName == memberLocalName &&
                reader.Depth == depth)
            {
                break;
            }

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "LinearRing")
            {
                return await ParseLinearRingAsync(context with { InheritedSrs = srs }, cancellationToken);
            }
        }

        throw new UnreadableGeometryException($"the {memberLocalName} has no LinearRing");
    }

    private static IEnumerable<Polygon> PolygonsOf(NtsGeometry polygonal)
        => Enumerable.Range(0, polygonal.NumGeometries).Select(index => (Polygon)polygonal.GetGeometryN(index));
}
