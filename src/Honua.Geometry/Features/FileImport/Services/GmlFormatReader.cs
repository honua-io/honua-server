// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Import.Domain;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Features.FileImport.Services;

internal static class GmlFormatReader
{
    internal const string GmlNs3 = "http://www.opengis.net/gml";

    internal const string GmlNs32 = "http://www.opengis.net/gml/3.2";

    private const int MaxGeometryCollectionDepth = 32;
    private const int MaxFeatureMembersScannedForCrs = 100;
    private const string FormatLabel = "GML";

    private static readonly char[] _coordinateSeparators = { ' ', '\n', '\r', '\t' };

    private readonly record struct GmlGeometryContext(XmlReader Reader, GeometryFactory Factory, GmlSrs InheritedSrs);

    private readonly record struct GmlCoordinateQuery(GmlSrs InheritedSrs, string PrimaryTag);

    private readonly record struct GmlCoordinatePayload(string Text, int? Dimension, GmlSrs ElementSrs);

    private static void EnsureXmlDepth(XmlReader reader)
        => BoundedXmlCoordinateTextReader.EnsureXmlDepth(reader, FormatLabel);

    private readonly record struct GmlSrs(int? Srid, bool SwapAxes, int? SrsDimension = null)
    {
        public static readonly GmlSrs None = new(null, false, null);
    }

    private static GmlSrs ResolveElementSrs(XmlReader reader, GmlSrs inherited)
        => ResolveElementSrs(
            reader.GetAttribute("srsName"),
            reader.GetAttribute("srsDimension") ?? reader.GetAttribute("dimension"),
            inherited);

    private static GmlSrs ResolveElementSrs(string? srsName, GmlSrs inherited)
        => ResolveElementSrs(srsName, null, inherited);

    private static GmlSrs ResolveElementSrs(string? srsName, string? srsDimensionText, GmlSrs inherited)
    {
        var dimension = ParseSrsDimension(srsDimensionText) ?? inherited.SrsDimension;
        if (string.IsNullOrWhiteSpace(srsName))
        {
            return inherited with { SrsDimension = dimension };
        }

        var srid = ParseSrsNameToSrid(srsName);
        if (srid is null)
        {
            return inherited with { SrsDimension = dimension };
        }

        return new GmlSrs(srid, RequiresAxisSwap(srsName, srid.Value), dimension);
    }

    private static int? ParseSrsDimension(string? srsDimensionText)
    {
        if (!string.IsNullOrWhiteSpace(srsDimensionText) &&
            int.TryParse(srsDimensionText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var dim) &&
            dim is 2 or 3)
        {
            return dim;
        }

        return null;
    }

    private static bool RequiresAxisSwap(string srsName, int srid)
        => UsesAuthorityAxisOrder(srsName) && GeographicSridClassifier.IsGeographicSrid(srid);

    private static bool UsesAuthorityAxisOrder(string srsName)
    {
        var s = srsName.Trim();

        // CRS84 (in any spelling) is explicitly long/lat regardless of its URN wrapper.
        if (s.EndsWith("CRS84", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith("CRS:84", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return s.StartsWith("urn:", StringComparison.OrdinalIgnoreCase)
            || s.Contains("/def/crs/", StringComparison.OrdinalIgnoreCase);
    }

    private static void SwapXy(Coordinate coordinate)
        => (coordinate.X, coordinate.Y) = (coordinate.Y, coordinate.X);

    private static void SwapXy(Coordinate[] coordinates)
    {
        foreach (var coordinate in coordinates)
        {
            SwapXy(coordinate);
        }
    }

    internal static async Task<int?> TryDetectSridAsync(Stream stream, CancellationToken cancellationToken)
        => (await InspectCoordinateSystemAsync(stream, cancellationToken)).DetectedSrid;

    internal static async Task<ImportCoordinateSystem> InspectCoordinateSystemAsync(Stream stream, CancellationToken cancellationToken)
    {
        var settings = BuildXmlReaderSettings();
        using var reader = XmlReader.Create(stream, settings);
        var featureMembers = 0;

        // The CRS can sit on the collection, its envelope or only on each geometry, so scan into the first
        // feature members rather than stopping where they begin. Inside a member only GML geometry elements
        // count; an application element's srsName says nothing about the geometry.
        while (await reader.ReadAsync() && featureMembers <= MaxFeatureMembersScannedForCrs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            var srsName = reader.GetAttribute("srsName");
            if (!string.IsNullOrWhiteSpace(srsName) && (featureMembers == 0 || IsGmlNamespace(reader.NamespaceURI)))
            {
                return ImportCoordinateSystem.FromDetection(ParseSrsNameToSrid(srsName), ImportCrsProvenance.FileMetadata);
            }

            if (reader.LocalName is "featureMember" or "member" or "featureMembers")
            {
                featureMembers++;
            }
        }

        return ImportCoordinateSystem.FromDetection(null, ImportCrsProvenance.Unknown);
    }

    internal static async IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var settings = BuildXmlReaderSettings();
        using var reader = XmlReader.Create(stream, settings);
        var geometryFactory = GeometryFactory.Floating;

        // Detect the global srsName on the FeatureCollection element so features without an
        // explicit per-geometry srsName get the right default CRS and axis order.
        var collectionSrs = GmlSrs.None;
        var collectionSrsResolved = false;
        var featureIndex = 0;

        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            var localName = reader.LocalName;

            // Capture the srsName from the root collection element
            if (!collectionSrsResolved && (localName is "FeatureCollection" or "SimpleFeatureCollection"))
            {
                var srsName = reader.GetAttribute("srsName");
                var srsDimension = reader.GetAttribute("srsDimension") ?? reader.GetAttribute("dimension");
                if (!string.IsNullOrWhiteSpace(srsName) || !string.IsNullOrWhiteSpace(srsDimension))
                {
                    collectionSrs = ResolveElementSrs(srsName, srsDimension, collectionSrs);
                    // Match the original guard: keep looking until a usable EPSG code is found, so a
                    // first collection element carrying an unparseable srsName does not lock in None.
                    collectionSrsResolved = collectionSrs.Srid is not null;
                }
            }
            else if (!collectionSrsResolved && reader.GetAttribute("srsName") is { Length: > 0 } envelopeSrsName)
            {
                // A collection-level envelope (gml:boundedBy) declares the CRS of geometries that carry none,
                // and detection reads the same attribute, so the axis order follows it too.
                collectionSrs = ResolveElementSrs(envelopeSrsName, collectionSrs);
                collectionSrsResolved = collectionSrs.Srid is not null;
            }

            // Enter a featureMember / member / featureMembers wrapper
            if (localName is "featureMember" or "member" or "featureMembers")
            {
                await foreach (var feature in ReadFeatureMemberAsync(reader, geometryFactory, collectionSrs, cancellationToken))
                {
                    yield return UnreadableSourceFeature.AtIndex(feature, featureIndex++);
                }
            }
        }
    }

    // -----------------------------------------------------------------------
    // Private helpers
    // -----------------------------------------------------------------------

    private static async IAsyncEnumerable<IFeature> ReadFeatureMemberAsync(
        XmlReader reader,
        GeometryFactory factory,
        GmlSrs inheritedSrs,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (reader.IsEmptyElement)
        {
            yield break;
        }

        var wrapperLocalName = reader.LocalName;
        var wrapperDepth = reader.Depth;

        // Advance into the wrapper element
        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement &&
                reader.LocalName == wrapperLocalName &&
                reader.Depth == wrapperDepth)
            {
                yield break;
            }

            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            // The first child element is the application-schema feature type
            // (e.g. <sf:SomeFeature>, <gml:boundedBy>, etc.) Skip gml:boundedBy
            if (reader.LocalName == "boundedBy")
            {
                await reader.SkipAsync();
                continue;
            }

            var feature = await ParseFeatureElementAsync(reader, factory, inheritedSrs, cancellationToken);
            if (feature != null)
            {
                yield return feature;
            }
        }
    }

    private static async Task<IFeature?> ParseFeatureElementAsync(
        XmlReader reader,
        GeometryFactory factory,
        GmlSrs inheritedSrs,
        CancellationToken cancellationToken)
    {
        if (reader.IsEmptyElement)
        {
            return null;
        }

        var featureLocalName = reader.LocalName;
        var featureDepth = reader.Depth;
        var attributes = new AttributesTable();
        NtsGeometry? geometry = null;
        string? unreadableReason = null;

        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement &&
                reader.LocalName == featureLocalName &&
                reader.Depth == featureDepth)
            {
                break;
            }

            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            var childNs = reader.NamespaceURI;
            var childLocal = reader.LocalName;

            // GML geometry elements are in the GML namespace
            if (IsGmlNamespace(childNs))
            {
                var parsed = await TryReadFeatureGeometryAsync(new GmlGeometryContext(reader, factory, inheritedSrs), cancellationToken);
                unreadableReason ??= parsed.UnreadableReason;
                if (parsed.Geometry != null || parsed.UnreadableReason != null)
                {
                    geometry = parsed.Geometry ?? geometry;
                    continue;
                }
            }

            // Property wrapper: the child of a non-GML property element may be a geometry
            if (childLocal == "boundedBy")
            {
                await reader.SkipAsync();
                continue;
            }

            // Try to read property value — may be a geometry or a text value
            var propertyLocalName = childLocal;
            var attributeName = AttributeNameOf(reader);
            var propertyDepth = reader.Depth;
            if (reader.IsEmptyElement)
            {
                AddAttribute(attributes, attributeName, IsNil(reader) ? null : string.Empty);
                continue;
            }

            // Peek inside the property element
            NtsGeometry? propertyGeom = null;
            StringBuilder? propertyTextBuilder = null;

            while (await reader.ReadAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureXmlDepth(reader);

                if (reader.NodeType == XmlNodeType.EndElement &&
                    reader.LocalName == propertyLocalName &&
                    reader.Depth == propertyDepth)
                {
                    break;
                }

                if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA)
                {
                    BoundedXmlCoordinateTextReader.AppendBoundedText(propertyTextBuilder ??= new StringBuilder(), reader.Value, FormatLabel);
                    continue;
                }

                if (reader.NodeType == XmlNodeType.Element && IsGmlNamespace(reader.NamespaceURI))
                {
                    var parsed = await TryReadFeatureGeometryAsync(new GmlGeometryContext(reader, factory, inheritedSrs), cancellationToken);
                    unreadableReason ??= parsed.UnreadableReason;
                    propertyGeom = parsed.Geometry ?? propertyGeom;
                }
            }

            if (propertyGeom != null)
            {
                geometry = propertyGeom;
            }
            else if (propertyTextBuilder != null)
            {
                AddAttribute(attributes, attributeName, propertyTextBuilder.ToString());
            }
        }

        if (unreadableReason != null)
        {
            return UnreadableSourceFeature.Unplaced(unreadableReason);
        }

        if (geometry == null && attributes.Count == 0)
        {
            return null;
        }

        return new Feature(geometry, WithRepeatedValuesAsArrays(attributes));
    }

    // A geometry element whose coordinates cannot be read is skipped to its end tag so the rest of the
    // feature is still read, and the feature is then reported as unreadable.
    private static async Task<(NtsGeometry? Geometry, string? UnreadableReason)> TryReadFeatureGeometryAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        var (localName, depth) = (reader.LocalName, reader.Depth);
        try
        {
            return (await TryParseGeometryAsync(context, 0, cancellationToken), null);
        }
        catch (UnreadableGeometryException ex)
        {
            while (!(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth && reader.LocalName == localName)
                && !(reader.Depth == depth && reader.IsEmptyElement)
                && await reader.ReadAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureXmlDepth(reader);
            }

            return (null, $"the {localName} geometry could not be read: {ex.Message}");
        }
    }

    private static async Task<NtsGeometry?> TryParseGeometryAsync(
        GmlGeometryContext context,
        int collectionDepth,
        CancellationToken cancellationToken)
    {
        // A self-closing geometry element has no end tag; reading on would take the next feature's coordinates.
        if (context.Reader.IsEmptyElement && IsGeometryElement(context.Reader.LocalName))
        {
            throw new UnreadableGeometryException($"the {context.Reader.LocalName} element is empty");
        }

        return context.Reader.LocalName switch
        {
            "Point" => await ParsePointAsync(context.Reader, context.Factory, context.InheritedSrs, cancellationToken),
            "LineString" or "Curve" => await ParseLineStringAsync(context, cancellationToken),
            "LinearRing" => await ParseLinearRingAsync(context.Reader, context.Factory, context.InheritedSrs, cancellationToken),
            "Polygon" => await ParsePolygonAsync(context.Reader, context.Factory, context.InheritedSrs, cancellationToken),
            "Surface" => await ParseSurfaceAsync(context.Reader, context.Factory, context.InheritedSrs, cancellationToken),
            "MultiPoint" => await ParseMultiPointAsync(context.Reader, context.Factory, context.InheritedSrs, cancellationToken),
            "MultiLineString" or "MultiCurve" => await ParseMultiLineStringAsync(context.Reader, context.Factory, context.InheritedSrs, cancellationToken),
            "MultiPolygon" or "MultiSurface" => await ParseMultiPolygonAsync(context.Reader, context.Factory, context.InheritedSrs, cancellationToken),
            "MultiGeometry" or "GeometryCollection" => await ParseGeometryCollectionAsync(context, collectionDepth, cancellationToken),
            _ => null
        };
    }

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
                var coords = await BoundedXmlCoordinateTextReader.ReadElementTextAsync(reader, FormatLabel, cancellationToken);
                return new GmlCoordinatePayload(coords, posDimension, srs);
            }
        }

        return null;
    }

    private static async Task<Point?> ParsePointAsync(
        XmlReader reader,
        GeometryFactory factory,
        GmlSrs inheritedSrs,
        CancellationToken cancellationToken)
    {
        var payload = await ReadGeometryCoordinatesAsync(reader, new GmlCoordinateQuery(inheritedSrs, "pos"), cancellationToken)
            ?? throw new UnreadableGeometryException("the Point has no position");
        var coordinate = ParsePos(payload.Text, payload.Dimension)
            ?? throw new UnreadableGeometryException("the position is not a list of numbers");

        if (payload.ElementSrs.SwapAxes)
        {
            SwapXy(coordinate);
        }

        var point = factory.CreatePoint(coordinate);
        if (payload.ElementSrs.Srid is { } srid)
        {
            point.SRID = srid;
        }

        return point;
    }

    // Reads every position of a line or ring in document order: one posList or coordinates list, a run of
    // pos elements, or the positions of each LineStringSegment of a Curve joined end to start.
    private static async Task<(Coordinate[] Coordinates, GmlSrs ElementSrs)> ReadLinePositionsAsync(
        XmlReader reader,
        GmlSrs inheritedSrs,
        CancellationToken cancellationToken)
    {
        var elementLocalName = reader.LocalName;
        if (reader.IsEmptyElement)
        {
            throw new UnreadableGeometryException($"the {elementLocalName} element is empty");
        }

        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, inheritedSrs);
        var coordinates = new List<Coordinate>();
        int? segmentStart = null;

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

            if (IsNonLinearCurveSegment(reader.LocalName))
            {
                throw new UnreadableGeometryException($"the {reader.LocalName} curve segment is not supported");
            }

            if (reader.LocalName is "LineStringSegment" or "posList" or "coordinates")
            {
                segmentStart = coordinates.Count;
            }

            if (reader.LocalName is "posList" or "coordinates" or "pos")
            {
                await AppendPositionsAsync(reader, coordinates, srs.SrsDimension, cancellationToken);
                if (segmentStart is { } start && coordinates.Count > start)
                {
                    DropRepeatedJoinPosition(coordinates, start);
                    segmentStart = null;
                }
            }
        }

        if (srs.SwapAxes)
        {
            coordinates.ForEach(SwapXy);
        }

        return (coordinates.ToArray(), srs);
    }

    private static async Task AppendPositionsAsync(
        XmlReader reader,
        List<Coordinate> coordinates,
        int? inheritedDimension,
        CancellationToken cancellationToken)
    {
        var isSinglePosition = reader.LocalName == "pos";
        var dimension = ParseSrsDimension(reader.GetAttribute("srsDimension") ?? reader.GetAttribute("dimension")) ?? inheritedDimension;
        var text = await BoundedXmlCoordinateTextReader.ReadElementTextAsync(reader, FormatLabel, cancellationToken);
        if (isSinglePosition)
        {
            coordinates.Add(ParsePos(text, dimension)
                ?? throw new UnreadableGeometryException("a position is not a list of numbers"));
        }
        else
        {
            coordinates.AddRange(ParsePosList(text, dimension));
        }

        BoundedXmlCoordinateTextReader.EnsureVertexCount(coordinates.Count, FormatLabel);
    }

    private static void DropRepeatedJoinPosition(List<Coordinate> coordinates, int segmentStart)
    {
        if (segmentStart == 0)
        {
            return;
        }

        if (!coordinates[segmentStart].Equals2D(coordinates[segmentStart - 1]))
        {
            throw new UnreadableGeometryException("a curve segment does not start where the previous segment ends");
        }

        coordinates.RemoveAt(segmentStart);
    }

    private static bool IsNonLinearCurveSegment(string localName)
        => localName is "Arc" or "ArcString" or "ArcByBulge" or "ArcByCenterPoint" or "ArcStringByBulge"
            or "Bezier" or "BSpline" or "Clothoid" or "Circle" or "CircleByCenterPoint" or "CubicSpline"
            or "Geodesic" or "GeodesicString" or "OffsetCurve";

    private static async Task<LineString> ParseLineStringAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var (coordinates, elementSrs) = await ReadLinePositionsAsync(context.Reader, context.InheritedSrs, cancellationToken);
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
        XmlReader reader,
        GeometryFactory factory,
        GmlSrs inheritedSrs,
        CancellationToken cancellationToken)
    {
        var (coordinates, elementSrs) = await ReadLinePositionsAsync(reader, inheritedSrs, cancellationToken);
        coordinates = EnsureClosedRing(coordinates);
        if (coordinates.Length < 4)
        {
            throw new UnreadableGeometryException("a ring has fewer than 3 distinct positions");
        }

        var ring = factory.CreateLinearRing(coordinates);
        if (elementSrs.Srid is { } srid)
        {
            ring.SRID = srid;
        }

        return ring;
    }

    private static async Task<Polygon> ParsePolygonAsync(
        XmlReader reader,
        GeometryFactory factory,
        GmlSrs inheritedSrs,
        CancellationToken cancellationToken)
    {
        if (reader.IsEmptyElement)
        {
            throw new UnreadableGeometryException($"the {reader.LocalName} element is empty");
        }

        var elementLocalName = reader.LocalName;
        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, inheritedSrs);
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
                outerRing = await ParseRingMemberAsync(reader, factory, srs, cancellationToken);
            }
            else if (reader.LocalName is "innerBoundaryIs" or "interior")
            {
                if (innerRings.Count >= BoundedXmlCoordinateTextReader.MaxPolygonRings)
                {
                    throw new InvalidDataException(
                        $"GML polygon interior ring count exceeds the maximum of {BoundedXmlCoordinateTextReader.MaxPolygonRings:N0}.");
                }

                innerRings.Add(await ParseRingMemberAsync(reader, factory, srs, cancellationToken));
            }
            else if (reader.LocalName == "LinearRing")
            {
                // GML 2 may nest LinearRing directly under Polygon
                var ring = await ParseLinearRingAsync(reader, factory, srs, cancellationToken);
                outerRing ??= ring;
            }
        }

        if (outerRing == null)
        {
            throw new UnreadableGeometryException($"the {elementLocalName} has no exterior ring");
        }

        var polygon = factory.CreatePolygon(outerRing, innerRings.Count > 0 ? innerRings.ToArray() : null);
        if (srid.HasValue)
        {
            polygon.SRID = srid.Value;
        }

        return polygon;
    }

    private static async Task<LinearRing> ParseRingMemberAsync(
        XmlReader reader,
        GeometryFactory factory,
        GmlSrs inheritedSrs,
        CancellationToken cancellationToken)
    {
        var memberLocalName = reader.LocalName;
        if (reader.IsEmptyElement)
        {
            throw new UnreadableGeometryException($"the {memberLocalName} element is empty");
        }

        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, inheritedSrs);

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
                return await ParseLinearRingAsync(reader, factory, srs, cancellationToken);
            }
        }

        throw new UnreadableGeometryException($"the {memberLocalName} has no LinearRing");
    }

    // Patches are kept as they are; the import validity gate decides whether overlapping or adjoining patches
    // are dissolved, refused or stored.
    private static async Task<NtsGeometry> ParseSurfaceAsync(
        XmlReader reader,
        GeometryFactory factory,
        GmlSrs inheritedSrs,
        CancellationToken cancellationToken)
    {
        var elementLocalName = reader.LocalName;
        if (reader.IsEmptyElement)
        {
            throw new UnreadableGeometryException($"the {elementLocalName} element is empty");
        }

        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, inheritedSrs);
        var patches = new List<Polygon>();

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

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName is "PolygonPatch" or "Triangle" or "Rectangle")
            {
                patches.Add(await ParsePolygonAsync(reader, factory, srs, cancellationToken));
            }
        }

        NtsGeometry surface = patches.Count switch
        {
            0 => throw new UnreadableGeometryException($"the {elementLocalName} has no polygon patch"),
            1 => patches[0],
            _ => factory.CreateMultiPolygon(patches.ToArray())
        };

        if (srs.Srid is { } srid)
        {
            surface.SRID = srid;
        }

        return surface;
    }

    private static IEnumerable<Polygon> PolygonsOf(NtsGeometry polygonal)
        => Enumerable.Range(0, polygonal.NumGeometries).Select(index => (Polygon)polygonal.GetGeometryN(index));

    private static async Task<MultiPoint?> ParseMultiPointAsync(
        XmlReader reader,
        GeometryFactory factory,
        GmlSrs inheritedSrs,
        CancellationToken cancellationToken)
    {
        if (reader.IsEmptyElement)
        {
            return null;
        }

        var elementLocalName = reader.LocalName;
        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, inheritedSrs);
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
                var point = await ParsePointAsync(reader, factory, srs, cancellationToken);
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

        var multiPoint = factory.CreateMultiPoint(points.ToArray());
        if (srid.HasValue)
        {
            multiPoint.SRID = srid.Value;
        }

        return multiPoint;
    }

    private static async Task<MultiLineString?> ParseMultiLineStringAsync(
        XmlReader reader,
        GeometryFactory factory,
        GmlSrs inheritedSrs,
        CancellationToken cancellationToken)
    {
        if (reader.IsEmptyElement)
        {
            return null;
        }

        var elementLocalName = reader.LocalName;
        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, inheritedSrs);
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

            if (reader.NodeType == XmlNodeType.Element &&
                reader.LocalName is "LineString" or "Curve" or "lineStringMember" or "curveMember")
            {
                if (reader.LocalName is "lineStringMember" or "curveMember")
                {
                    // wrapper element — advance to the actual geometry inside
                    continue;
                }

                lines.Add(await ParseLineStringAsync(new GmlGeometryContext(reader, factory, srs), cancellationToken));
            }
        }

        if (lines.Count == 0)
        {
            return null;
        }

        var multiLine = factory.CreateMultiLineString(lines.ToArray());
        if (srid.HasValue)
        {
            multiLine.SRID = srid.Value;
        }

        return multiLine;
    }

    private static async Task<MultiPolygon?> ParseMultiPolygonAsync(
        XmlReader reader,
        GeometryFactory factory,
        GmlSrs inheritedSrs,
        CancellationToken cancellationToken)
    {
        if (reader.IsEmptyElement)
        {
            return null;
        }

        var elementLocalName = reader.LocalName;
        var depth = reader.Depth;
        var srs = ResolveElementSrs(reader, inheritedSrs);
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

            if (reader.NodeType == XmlNodeType.Element &&
                reader.LocalName is "Polygon" or "Surface" or "polygonMember" or "surfaceMember")
            {
                if (reader.LocalName is "polygonMember" or "surfaceMember")
                {
                    // wrapper element — advance to the actual geometry inside
                    continue;
                }

                if (reader.LocalName == "Surface")
                {
                    polygons.AddRange(PolygonsOf(await ParseSurfaceAsync(reader, factory, srs, cancellationToken)));
                }
                else
                {
                    polygons.Add(await ParsePolygonAsync(reader, factory, srs, cancellationToken));
                }
            }
        }

        if (polygons.Count == 0)
        {
            return null;
        }

        var multiPolygon = factory.CreateMultiPolygon(polygons.ToArray());
        if (srid.HasValue)
        {
            multiPolygon.SRID = srid.Value;
        }

        return multiPolygon;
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
        var memberContext = new GmlGeometryContext(reader, context.Factory, srs);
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
            or "MultiPoint" or "MultiLineString" or "MultiCurve" or "MultiPolygon" or "MultiSurface"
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

    // -----------------------------------------------------------------------
    // Coordinate parsers
    // -----------------------------------------------------------------------

    private static Coordinate? ParsePos(string posText, int? srsDimension = null)
    {
        if (posText.Contains(','))
        {
            return ParseGml2Coordinates(posText.Trim()) is [var tuple] ? tuple : null;
        }

        var parts = posText.Trim().Split(_coordinateSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
            !double.IsFinite(x) ||
            !double.IsFinite(y))
        {
            return null;
        }

        if (srsDimension != 2 && parts.Length >= 3)
        {
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z) ||
                !double.IsFinite(z))
            {
                return null;
            }

            return new CoordinateZ(x, y, z);
        }

        return new Coordinate(x, y);
    }

    private static Coordinate[] ParsePosList(string text, int? srsDimension = null)
    {
        var trimmed = text.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return [];
        }

        // GML 2 coordinates element uses comma-delimited tuples
        if (trimmed.Contains(','))
        {
            return ParseGml2Coordinates(trimmed);
        }

        // GML 3 posList: flat space-separated ordinates
        return ParseGml3PosList(trimmed, srsDimension);
    }

    private static Coordinate[] EnsureClosedRing(Coordinate[] coordinates)
    {
        if (coordinates.Length >= 3 && !coordinates[0].Equals2D(coordinates[^1]))
        {
            var closed = new Coordinate[coordinates.Length + 1];
            Array.Copy(coordinates, closed, coordinates.Length);
            closed[^1] = coordinates[0].Copy();
            return closed;
        }

        return coordinates;
    }

    private static Coordinate[] ParseGml2Coordinates(string text)
    {
        BoundedXmlCoordinateTextReader.EnsureCoordinateLength(text, FormatLabel);
        var tuples = text.Split(_coordinateSeparators, StringSplitOptions.RemoveEmptyEntries);
        BoundedXmlCoordinateTextReader.EnsureVertexCount(tuples.Length, FormatLabel);

        return tuples
            .Select(tuple => ParseGml2CoordinateTuple(tuple)
                ?? throw new UnreadableGeometryException("a coordinates tuple is not an x,y[,z] number list"))
            .ToArray();
    }

    private static Coordinate? ParseGml2CoordinateTuple(string tuple)
    {
        var parts = tuple.Split(',');
        if (parts.Length < 2)
        {
            return null;
        }

        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
            !double.IsFinite(x) ||
            !double.IsFinite(y))
        {
            return null;
        }

        if (parts.Length >= 3)
        {
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z) ||
                !double.IsFinite(z))
            {
                return null;
            }

            return new CoordinateZ(x, y, z);
        }

        return new Coordinate(x, y);
    }

    private static double ParseOrdinate(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : throw new UnreadableGeometryException("the posList holds a value that is not a finite number");

    private static Coordinate[] ParseGml3PosList(string text, int? srsDimension = null)
    {
        BoundedXmlCoordinateTextReader.EnsureCoordinateLength(text, FormatLabel);
        var parts = text.Split(_coordinateSeparators, StringSplitOptions.RemoveEmptyEntries);
        var is3D = srsDimension switch
        {
            3 => parts.Length >= 3,
            2 => false,
            _ => parts.Length >= 3 && parts.Length % 3 == 0 && parts.Length % 2 != 0
        };

        var stride = is3D ? 3 : 2;
        BoundedXmlCoordinateTextReader.EnsureVertexCount(parts.Length / stride, FormatLabel);
        if (parts.Length % stride != 0)
        {
            throw new UnreadableGeometryException($"the posList has {parts.Length} values, not a whole number of {stride}-value positions");
        }

        var coords = new List<Coordinate>(parts.Length / stride);
        for (var i = 0; i < parts.Length; i += stride)
        {
            var ordinates = parts.AsSpan(i, stride).ToArray().Select(ParseOrdinate).ToArray();
            coords.Add(is3D ? new CoordinateZ(ordinates[0], ordinates[1], ordinates[2]) : new Coordinate(ordinates[0], ordinates[1]));
        }

        return coords.ToArray();
    }

    // -----------------------------------------------------------------------
    // SRS / namespace helpers
    // -----------------------------------------------------------------------

    internal static int? ParseSrsNameToSrid(string? srsName)
    {
        if (string.IsNullOrWhiteSpace(srsName))
        {
            return null;
        }

        var trimmed = srsName.Trim();

        // OGC CRS84 (urn:ogc:def:crs:OGC:1.3:CRS84, CRS:84, .../def/crs/OGC/1.3/CRS84) is WGS 84 in long/lat order,
        // the order this reader reads as written. It precedes the trailing-code parse, which would read "CRS:84" as 84.
        if (trimmed.EndsWith("CRS84", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("CRS:84", StringComparison.OrdinalIgnoreCase))
        {
            return 4326;
        }

        // "EPSG:4326", "http://www.opengis.net/gml/srs/epsg.xml#4326", "http://www.opengis.net/def/crs/EPSG/0/4326"
        return PositiveCodeAfter(trimmed, ':')
            ?? PositiveCodeAfter(trimmed, '#')
            ?? (trimmed.Contains("/def/crs/EPSG/", StringComparison.OrdinalIgnoreCase) ? PositiveCodeAfter(trimmed, '/') : null);
    }

    private static int? PositiveCodeAfter(string srsName, char separator)
    {
        var separatorIndex = srsName.LastIndexOf(separator);
        return separatorIndex >= 0
            && int.TryParse(srsName.AsSpan(separatorIndex + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
            && code > 0
                ? code
                : null;
    }

    private static bool IsGmlNamespace(string? ns)
        => ns is GmlNs3 or GmlNs32;

    // Generic property elements (<app:property name="population">) name the attribute themselves; element names
    // are XML-encoded field names (_x0020_ for a space).
    private static string AttributeNameOf(XmlReader reader)
        => reader.LocalName == "property" && reader.GetAttribute("name") is { Length: > 0 } named
            ? named
            : XmlConvert.DecodeName(reader.LocalName);

    private static bool IsNil(XmlReader reader)
        => reader.GetAttribute("nil", "http://www.w3.org/2001/XMLSchema-instance")?.Trim() is "true" or "1";

    // A repeated property keeps every value, as a list, instead of the last one silently replacing the others.
    private static void AddAttribute(AttributesTable attributes, string name, string? value)
    {
        if (!attributes.Exists(name))
        {
            attributes.Add(name, value);
        }
        else if (attributes[name] is List<string?> repeated)
        {
            repeated.Add(value);
        }
        else
        {
            attributes[name] = new List<string?> { attributes[name] as string, value };
        }
    }

    private static AttributesTable WithRepeatedValuesAsArrays(AttributesTable attributes)
    {
        foreach (var name in attributes.GetNames())
        {
            if (attributes[name] is List<string?> repeated)
            {
                attributes[name] = repeated.ToArray();
            }
        }

        return attributes;
    }

    private static XmlReaderSettings BuildXmlReaderSettings()
        => BoundedXmlCoordinateTextReader.CreateReaderSettings();
}
