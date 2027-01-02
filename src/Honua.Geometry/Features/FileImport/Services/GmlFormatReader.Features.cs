// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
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

            // Try to read property value — may be a geometry, nested structure, or a text value
            var attributeName = AttributeNameOf(reader);
            context.Budget.AddAttribute(attributeName);
            if (reader.IsEmptyElement)
            {
                AddAttribute(attributes, attributeName, IsNil(reader) ? null : string.Empty);
                continue;
            }

            var property = await ReadPropertyNodeAsync(context, cancellationToken);
            unreadableReason ??= property.UnreadableReason;
            if (property.Geometry != null)
            {
                geometry = property.Geometry;
            }
            else if (property.Node.Children != null)
            {
                if (SerializePropertyNode(property.Node) is { } structure)
                {
                    AddAttribute(attributes, attributeName, structure);
                }
                else
                {
                    unreadableReason ??= $"the property '{attributeName}' is nested too deeply to store";
                }
            }
            else if (property.Node.Text != null)
            {
                AddAttribute(attributes, attributeName, property.Node.Text.ToString());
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
            var geometry = await TryParseGeometryAsync(context, 0, cancellationToken);
            return geometry is null && IsGeometryElement(localName)
                ? (null, $"the {localName} geometry has no readable member")
                : (geometry, null);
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

    private readonly record struct PropertyReadResult(
        XmlPropertyNode Node,
        NtsGeometry? Geometry,
        string? UnreadableReason);

    private sealed class XmlPropertyNode
    {
        public bool IsNil { get; init; }
        public bool IsGmlElement { get; init; }
        public StringBuilder? Text { get; set; }
        public Dictionary<string, List<XmlPropertyNode>>? Children { get; set; }

        public void AddChild(string name, XmlPropertyNode child)
        {
            Children ??= new Dictionary<string, List<XmlPropertyNode>>(StringComparer.Ordinal);
            if (!Children.TryGetValue(name, out var list))
            {
                list = [];
                Children[name] = list;
            }

            list.Add(child);
        }

        // A GML element around a lone value, such as gml:TimeInstant, adds no structure of its own.
        public void UnwrapLoneGmlValue()
        {
            if (Text is null
                && Children is { Count: 1 }
                && Children.Values.First() is [{ IsGmlElement: true, Children: null, Text: { } value }])
            {
                (Text, Children) = (value, null);
            }
        }
    }

    private sealed class PropertyReadState(XmlPropertyNode node)
    {
        public XmlPropertyNode Node { get; } = node;
        public NtsGeometry? Geometry { get; set; }
        public string? UnreadableReason { get; set; }

        public PropertyReadResult ToResult() => new(Node, Geometry, UnreadableReason);
    }

    private static async Task<PropertyReadResult> ReadPropertyNodeAsync(
        GmlGeometryContext context,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        if (reader.IsEmptyElement)
        {
            var isNil = IsNil(reader);
            var emptyNode = new XmlPropertyNode
            {
                IsNil = isNil,
                IsGmlElement = IsGmlNamespace(reader.NamespaceURI),
                Text = isNil ? null : new StringBuilder()
            };
            return new PropertyReadResult(emptyNode, null, null);
        }

        var (localName, depth) = (reader.LocalName, reader.Depth);
        var state = new PropertyReadState(new XmlPropertyNode
        {
            IsNil = IsNil(reader),
            IsGmlElement = IsGmlNamespace(reader.NamespaceURI)
        });
        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);
            if (IsEndOfElement(reader, localName, depth))
            {
                break;
            }

            if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA)
            {
                context.Budget.AddText(reader.Value.Length);
                BoundedXmlCoordinateTextReader.AppendBoundedText(state.Node.Text ??= new StringBuilder(), reader.Value, FormatLabel);
            }
            else if (reader.NodeType == XmlNodeType.Element)
            {
                await ReadPropertyChildElementAsync(context, state, cancellationToken);
            }
        }

        state.Node.UnwrapLoneGmlValue();
        return state.ToResult();
    }

    private static async Task ReadPropertyChildElementAsync(
        GmlGeometryContext context,
        PropertyReadState state,
        CancellationToken cancellationToken)
    {
        var reader = context.Reader;
        if (IsGmlNamespace(reader.NamespaceURI))
        {
            var parsed = await TryReadFeatureGeometryAsync(context, cancellationToken);
            if (parsed.Geometry != null || parsed.UnreadableReason != null)
            {
                state.UnreadableReason ??= parsed.UnreadableReason;
                state.Geometry = parsed.Geometry ?? state.Geometry;
                return;
            }
        }

        var childName = AttributeNameOf(reader);
        context.Budget.AddAttribute(childName);
        var child = await ReadPropertyNodeAsync(context, cancellationToken);
        state.UnreadableReason ??= child.UnreadableReason;
        state.Geometry = child.Geometry ?? state.Geometry;
        state.Node.AddChild(childName, child.Node);
    }

    // Null when the structure is nested deeper than a JSON reader accepts.
    private static JsonElement? SerializePropertyNode(XmlPropertyNode node)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WritePropertyNode(writer, node);
        }

        try
        {
            using var document = JsonDocument.Parse(buffer.WrittenMemory);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void WritePropertyNode(Utf8JsonWriter writer, XmlPropertyNode node)
    {
        if (node.Children is null)
        {
            if (node.IsNil)
                writer.WriteNullValue();
            else
                writer.WriteStringValue(node.Text?.ToString() ?? string.Empty);
            return;
        }

        writer.WriteStartObject();
        if (node.Text is { Length: > 0 } text)
            writer.WriteString("#text", text.ToString());
        WritePropertyChildren(writer, node.Children);
        writer.WriteEndObject();
    }

    private static void WritePropertyChildren(Utf8JsonWriter writer, Dictionary<string, List<XmlPropertyNode>> children)
    {
        foreach (var (name, items) in children)
        {
            writer.WritePropertyName(name);
            if (items.Count == 1)
            {
                WritePropertyNode(writer, items[0]);
                continue;
            }

            writer.WriteStartArray();
            foreach (var item in items)
                WritePropertyNode(writer, item);
            writer.WriteEndArray();
        }
    }
}
