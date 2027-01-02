// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Features.FileImport.Services;

internal static partial class GmlFormatReader
{
    // Reads every position of a line or ring in document order: one posList or coordinates list, a run of
    // pos elements, or the positions of each LineStringSegment of a Curve joined end to start.
    private static async Task<(Coordinate[] Coordinates, GmlSrs ElementSrs)> ReadLinePositionsAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        var elementLocalName = reader.LocalName;
        if (reader.IsEmptyElement)
        {
            throw new UnreadableGeometryException($"the {elementLocalName} element is empty");
        }

        var depth = reader.Depth;
        var positions = new LinePositions(context, ResolveElementSrs(reader, context.InheritedSrs));
        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (IsEndOfElement(reader, elementLocalName, depth))
            {
                break;
            }

            if (reader.NodeType == XmlNodeType.Element)
            {
                await positions.ReadElementAsync(cancellationToken);
            }
        }

        var coordinates = positions.ToArray();
        context.Budget.AddVertices(coordinates.Length);
        return (coordinates, positions.Srs);
    }

    private static bool IsEndOfElement(XmlReader reader, string elementLocalName, int depth)
        => reader.NodeType == XmlNodeType.EndElement && reader.LocalName == elementLocalName && reader.Depth == depth;

    private sealed class LinePositions(GmlGeometryContext context, GmlSrs srs)
    {
        private readonly XmlReader _reader = context.Reader;
        private readonly List<Coordinate> _coordinates = [];
        private int? _segmentStart;

        public GmlSrs Srs => srs;

        public async Task ReadElementAsync(CancellationToken cancellationToken)
        {
            if (IsNonLinearCurveSegment(_reader.LocalName))
            {
                throw new UnreadableGeometryException($"the {_reader.LocalName} curve segment is not supported");
            }

            if (_reader.LocalName is "LineStringSegment" or "posList" or "coordinates")
            {
                _segmentStart = _coordinates.Count;
            }

            if (_reader.LocalName is "posList" or "coordinates" or "pos")
            {
                await AppendPositionsAsync(cancellationToken);
                if (_segmentStart is { } start && _coordinates.Count > start)
                {
                    JoinToPreviousSegment(start);
                    _segmentStart = null;
                }
            }
        }

        public Coordinate[] ToArray()
        {
            if (srs.SwapAxes)
            {
                _coordinates.ForEach(SwapXy);
            }

            return _coordinates.ToArray();
        }

        private async Task AppendPositionsAsync(CancellationToken cancellationToken)
        {
            var isSinglePosition = _reader.LocalName == "pos";
            var dimension = ParseSrsDimension(_reader.GetAttribute("srsDimension") ?? _reader.GetAttribute("dimension")) ?? srs.SrsDimension;
            var text = await BoundedXmlCoordinateTextReader.ReadCoordinateTextAsync(_reader, FormatLabel, cancellationToken);
            EnsureRoomForPositions(context.Budget, text);
            if (isSinglePosition)
            {
                _coordinates.Add(ParsePos(text, dimension)
                    ?? throw new UnreadableGeometryException("a position is not a list of numbers"));
            }
            else
            {
                _coordinates.AddRange(ParsePosList(text, dimension, srs.Srid));
            }

            context.Budget.EnsureRoomForVertices(_coordinates.Count);
        }

        // Consecutive segments repeat the position where they meet; segments that do not meet are not bridged.
        private void JoinToPreviousSegment(int segmentStart)
        {
            if (segmentStart == 0)
            {
                return;
            }

            if (!_coordinates[segmentStart].Equals2D(_coordinates[segmentStart - 1]))
            {
                throw new UnreadableGeometryException("a curve segment does not start where the previous segment ends");
            }

            _coordinates.RemoveAt(segmentStart);
        }
    }

    private static bool IsNonLinearCurveSegment(string localName)
        => localName is "Arc" or "ArcString" or "ArcByBulge" or "ArcByCenterPoint" or "ArcStringByBulge"
            or "Bezier" or "BSpline" or "Clothoid" or "Circle" or "CircleByCenterPoint" or "CubicSpline"
            or "Geodesic" or "GeodesicString" or "OffsetCurve";

    // Patches are kept as they are; the import validity gate decides whether overlapping or adjoining patches
    // are dissolved, refused or stored.
    private static async Task<NtsGeometry> ParseSurfaceAsync(GmlGeometryContext context, CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        var elementLocalName = reader.LocalName;
        if (reader.IsEmptyElement)
        {
            throw new UnreadableGeometryException($"the {elementLocalName} element is empty");
        }

        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, context.InheritedSrs);
        var patches = new List<Polygon>();
        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (IsEndOfElement(reader, elementLocalName, depth))
            {
                break;
            }

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName is "PolygonPatch" or "Triangle" or "Rectangle")
            {
                patches.Add(await ParsePolygonAsync(context with { InheritedSrs = srs }, cancellationToken));
            }
        }

        NtsGeometry surface = patches.Count switch
        {
            0 => throw new UnreadableGeometryException($"the {elementLocalName} has no polygon patch"),
            1 => patches[0],
            _ => context.Factory.CreateMultiPolygon(patches.ToArray())
        };
        surface.SRID = srs.Srid ?? surface.SRID;
        return surface;
    }

    private static async Task<NtsGeometry> ParseOrientableSurfaceAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        if (reader.IsEmptyElement)
        {
            throw new UnreadableGeometryException("the OrientableSurface element is empty");
        }

        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, context.InheritedSrs);
        var memberContext = context with { InheritedSrs = srs };
        var polygons = new List<Polygon>();

        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (IsEndOfElement(reader, "OrientableSurface", depth))
            {
                break;
            }

            if (reader.NodeType == XmlNodeType.Element)
            {
                await AddMultiPolygonMemberAsync(memberContext, polygons, cancellationToken);
            }
        }

        NtsGeometry result = polygons.Count switch
        {
            0 => throw new UnreadableGeometryException("the OrientableSurface has no base surface"),
            1 => polygons[0],
            _ => context.Factory.CreateMultiPolygon(polygons.ToArray())
        };
        result.SRID = srs.Srid ?? result.SRID;
        return result;
    }

    private static async Task<NtsGeometry> ParseOrientableCurveAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        if (reader.IsEmptyElement)
        {
            throw new UnreadableGeometryException("the OrientableCurve element is empty");
        }

        var depth = reader.Depth;
        var reverse = string.Equals(reader.GetAttribute("orientation")?.Trim(), "-", StringComparison.Ordinal);
        var srs = ResolveElementSrs(reader, context.InheritedSrs);
        var memberContext = context with { InheritedSrs = srs };
        var lines = new List<LineString>();
        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);
            if (IsEndOfElement(reader, "OrientableCurve", depth))
            {
                break;
            }

            if (reader.NodeType == XmlNodeType.Element)
            {
                await AddMultiLineMemberAsync(memberContext, lines, cancellationToken);
            }
        }

        var result = BuildOrientableCurve(lines, srs, context.Factory);
        return reverse ? ReverseCurve(result, context.Factory) : result;
    }

    private static NtsGeometry BuildOrientableCurve(List<LineString> lines, GmlSrs srs, GeometryFactory factory)
    {
        NtsGeometry result = lines.Count switch
        {
            0 => throw new UnreadableGeometryException("the OrientableCurve has no base curve"),
            1 => lines[0],
            _ => factory.CreateMultiLineString(lines.ToArray())
        };
        result.SRID = srs.Srid ?? result.SRID;
        return result;
    }

    private static NtsGeometry ReverseCurve(NtsGeometry curve, GeometryFactory factory)
    {
        if (curve is MultiLineString multi)
        {
            var reversed = LineStringsOf(multi)
                .Reverse()
                .Select(static line => (LineString)line.Reverse())
                .ToArray();
            var result = factory.CreateMultiLineString(reversed);
            result.SRID = multi.SRID;
            return result;
        }

        var single = curve.Reverse();
        single.SRID = curve.SRID;
        return single;
    }

    private static IEnumerable<LineString> LineStringsOf(NtsGeometry linear)
        => Enumerable.Range(0, linear.NumGeometries).Select(index => (LineString)linear.GetGeometryN(index));
}
