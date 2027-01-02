// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Text;
using System.Xml;
using NetTopologySuite.Features;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Features.FileImport.Services;

internal static partial class GmlFormatReader
{
    // -----------------------------------------------------------------------
    // Private helpers
    // -----------------------------------------------------------------------

    private static async IAsyncEnumerable<IFeature> ReadFeatureMemberAsync(
        GmlFeatureSource source,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var reader = source.Reader;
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

            if (reader.LocalName == "boundedBy")
            {
                await SkipElementToEndAsync(reader, cancellationToken);
                continue;
            }

            var feature = await ParseFeatureElementAsync(source.StartFeature(), cancellationToken);
            if (feature != null)
            {
                yield return feature;
            }
        }
    }

    private static async Task<IFeature?> ParseFeatureElementAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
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

            if (childLocal == "boundedBy")
            {
                await SkipElementToEndAsync(reader, cancellationToken);
                continue;
            }

            // GML geometry elements are in the GML namespace
            if (IsGmlNamespace(childNs))
            {
                var parsed = await TryReadFeatureGeometryAsync(context, cancellationToken);
                unreadableReason ??= parsed.UnreadableReason;
                if (parsed.Geometry != null || parsed.UnreadableReason != null)
                {
                    geometry = parsed.Geometry ?? geometry;
                    continue;
                }
            }

            // Try to read property value — may be a geometry or a text value
            var propertyLocalName = childLocal;
            var attributeName = AttributeNameOf(reader);
            context.Budget.AddAttribute(attributeName);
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
                    context.Budget.AddText(reader.Value.Length);
                    BoundedXmlCoordinateTextReader.AppendBoundedText(propertyTextBuilder ??= new StringBuilder(), reader.Value, FormatLabel);
                    continue;
                }

                if (reader.NodeType == XmlNodeType.Element && IsGmlNamespace(reader.NamespaceURI))
                {
                    var parsed = await TryReadFeatureGeometryAsync(context, cancellationToken);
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

    private static async Task SkipElementToEndAsync(XmlReader reader, CancellationToken cancellationToken)
    {
        if (reader.IsEmptyElement)
        {
            return;
        }

        var localName = reader.LocalName;
        var depth = reader.Depth;
        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (IsEndOfElement(reader, localName, depth))
            {
                return;
            }
        }
    }

    // A geometry element whose coordinates cannot be read is skipped to its end tag so the rest of the
    // feature is still read, and the feature is then reported as unreadable.
    private static async Task<(NtsGeometry? Geometry, string? UnreadableReason)> TryReadFeatureGeometryAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        var (localName, depth) = (reader.LocalName, reader.Depth);
        context.Budget.StartGeometry();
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
        var localName = context.Reader.LocalName;
        if (IsUnsupportedAggregateGeometry(localName))
        {
            throw CreateUnsupportedAggregateException(localName);
        }

        // A self-closing geometry element has no end tag; reading on would take the next feature's coordinates.
        if (context.Reader.IsEmptyElement && IsGeometryElement(localName))
        {
            throw new UnreadableGeometryException($"the {localName} element is empty");
        }

        return localName switch
        {
            "Point" => await ParsePointAsync(context, cancellationToken),
            "LineString" or "Curve" => await ParseLineStringAsync(context, cancellationToken),
            "LinearRing" => await ParseLinearRingAsync(context, cancellationToken),
            "Polygon" => await ParsePolygonAsync(context, cancellationToken),
            "Surface" => await ParseSurfaceAsync(context, cancellationToken),
            "OrientableSurface" => await ParseOrientableSurfaceAsync(context, cancellationToken),
            "OrientableCurve" => await ParseOrientableCurveAsync(context, cancellationToken),
            "MultiPoint" => await ParseMultiPointAsync(context, cancellationToken),
            "MultiLineString" or "MultiCurve" or "CompositeCurve" => await ParseMultiLineStringAsync(context, cancellationToken),
            "MultiPolygon" or "MultiSurface" or "CompositeSurface" => await ParseMultiPolygonAsync(context, cancellationToken),
            "MultiGeometry" or "GeometryCollection" => await ParseGeometryCollectionAsync(context, collectionDepth, cancellationToken),
            _ => null
        };
    }

    private static bool IsUnsupportedAggregateGeometry(string localName)
        => localName is "PolyhedralSurface" or "Tin" or "TriangulatedSurface"
            or "Solid" or "CompositeSolid" or "MultiSolid"
            or "Shell" or "Ring" or "GeometricComplex"
            or "TopoCurve" or "TopoSurface" or "TopoVolume";

    private static UnreadableGeometryException CreateUnsupportedAggregateException(string localName)
        => new($"the {localName} geometry is not supported");
}
