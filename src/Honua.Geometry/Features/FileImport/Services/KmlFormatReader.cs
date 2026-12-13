// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.FileImport.Services;

internal static partial class KmlFormatReader
{
    // Hand-edited KML often has spaces after the commas inside a tuple ("-157.8, 21.3, 0"); tuples are
    // separated by whitespace only, so spacing around a comma belongs to the tuple.
    [GeneratedRegex(@"\s*,\s*")]
    private static partial Regex CommaSpacing();

    private const int MaxMultiGeometryDepth = 32;
    private const string FormatLabel = "KML";

    private static readonly char[] _coordinateSeparators = { ' ', '\n', '\r', '\t' };

    private readonly record struct KmlParseContext(
        XmlReader Reader,
        GeometryFactory Factory,
        CancellationToken CancellationToken);

    internal static async IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Whitespace between inline elements in a name or description is part of the text.
        var settings = BoundedXmlCoordinateTextReader.CreateReaderSettings();
        settings.IgnoreWhitespace = false;
        using var reader = XmlReader.Create(stream, settings);
        var context = new KmlParseContext(reader, new GeometryFactory(new PrecisionModel(), 4326), cancellationToken);
        var placemarkIndex = 0;

        while (await ReadDocumentNodeAsync(reader))
        {
            cancellationToken.ThrowIfCancellationRequested();
            BoundedXmlCoordinateTextReader.EnsureXmlDepth(reader, FormatLabel);

            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Placemark")
            {
                continue;
            }

            yield return await TryReadPlacemarkAsync(context, placemarkIndex++);
        }
    }

    private static async Task<IFeature> TryReadPlacemarkAsync(KmlParseContext context, int placemarkIndex)
    {
        try
        {
            return await ParsePlacemarkAsync(context);
        }
        catch (XmlException ex)
        {
            throw NotWellFormed(ex);
        }
        catch (UnreadableGeometryException ex)
        {
            return new UnreadableSourceFeature(placemarkIndex, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not InvalidDataException)
        {
            // One malformed placemark is a reported row failure; the rest of the document is still read.
            return new UnreadableSourceFeature(placemarkIndex, "the placemark could not be read");
        }
    }

    // After an XmlException the reader cannot continue, so the document fails as a whole rather than
    // ending early with only the placemarks read so far.
    private static async Task<bool> ReadDocumentNodeAsync(XmlReader reader)
    {
        try
        {
            return await reader.ReadAsync();
        }
        catch (XmlException ex)
        {
            throw NotWellFormed(ex);
        }
    }

    private static InvalidDataException NotWellFormed(XmlException ex)
        => new(
            $"KML is not well-formed XML at line {ex.LineNumber}, position {ex.LinePosition}. "
            + "Fix the file, for example write '&' as '&amp;' or wrap HTML in CDATA, and import it again.",
            ex);

    private static void EnsureXmlDepth(XmlReader reader)
        => BoundedXmlCoordinateTextReader.EnsureXmlDepth(reader, FormatLabel);

    private static async Task<IFeature> ParsePlacemarkAsync(KmlParseContext context)
    {
        var reader = context.Reader;
        var attributes = new AttributesTable();
        if (reader.IsEmptyElement)
        {
            return new Feature(null, attributes);
        }

        NtsGeometry? geometry = null;

        // Reading an element's text consumes its end tag and leaves the reader on the following node,
        // often the geometry, so that node is reused instead of read past.
        var reuseCurrentNode = false;
        while (reuseCurrentNode || await reader.ReadAsync())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);
            reuseCurrentNode = false;

            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "Placemark")
                break;

            if (reader.NodeType == XmlNodeType.Element)
            {
                switch (reader.LocalName)
                {
                    case "name":
                        var name = await KmlElementText.ReadAsync(reader, context.CancellationToken);
                        AddOrReplaceAttribute(attributes, "name", name);
                        reuseCurrentNode = true;
                        break;
                    case "description":
                        var desc = await KmlElementText.ReadAsync(reader, context.CancellationToken);
                        AddOrReplaceAttribute(attributes, "description", desc);
                        reuseCurrentNode = true;
                        break;
                    case "ExtendedData":
                        await ParseExtendedDataAsync(reader, attributes, context.CancellationToken);
                        break;
                    case "Data":
                        await ParseDataElementAsync(reader, attributes, context.CancellationToken);
                        break;
                    case "SimpleData":
                        var simpleDataName = reader.GetAttribute("name");
                        var simpleDataValue = await KmlElementText.ReadAsync(reader, context.CancellationToken);
                        if (!string.IsNullOrWhiteSpace(simpleDataName))
                        {
                            AddOrReplaceAttribute(attributes, simpleDataName, simpleDataValue);
                        }
                        reuseCurrentNode = true;
                        break;
                    case "Point":
                        geometry = await ParsePointAsync(context);
                        break;
                    case "LineString":
                        geometry = await ParseLineStringAsync(context);
                        break;
                    case "Polygon":
                        geometry = await ParsePolygonAsync(context);
                        break;
                    case "MultiGeometry":
                        geometry = await ParseMultiGeometryAsync(context, depth: 0);
                        break;
                }
            }
        }

        return new Feature(geometry, attributes);
    }

    private static async Task ParseExtendedDataAsync(
        XmlReader reader,
        AttributesTable attributes,
        CancellationToken cancellationToken)
    {
        if (reader.IsEmptyElement)
        {
            return;
        }

        // Same hazard as ParsePlacemarkAsync: a SimpleData read leaves the reader on the next node,
        // so consecutive <SimpleData> siblings would drop every other one.
        var reuseCurrentNode = false;
        while (reuseCurrentNode || await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);
            reuseCurrentNode = false;

            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "ExtendedData")
                break;

            if (reader.NodeType != XmlNodeType.Element)
                continue;

            if (reader.LocalName == "Data")
            {
                await ParseDataElementAsync(reader, attributes, cancellationToken);
            }
            else if (reader.LocalName == "SimpleData")
            {
                var name = reader.GetAttribute("name");
                var value = await KmlElementText.ReadAsync(reader, cancellationToken);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    AddOrReplaceAttribute(attributes, name, value);
                }

                reuseCurrentNode = true;
            }
        }
    }

    private static async Task ParseDataElementAsync(
        XmlReader reader,
        AttributesTable attributes,
        CancellationToken cancellationToken)
    {
        var name = reader.GetAttribute("name");
        string? value = null;
        var dataDepth = reader.Depth;

        if (!reader.IsEmptyElement)
        {
            while (await reader.ReadAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureXmlDepth(reader);

                if (reader.NodeType == XmlNodeType.EndElement &&
                    reader.Depth == dataDepth &&
                    reader.LocalName == "Data")
                {
                    break;
                }

                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "value")
                {
                    value = await KmlElementText.ReadAsync(reader, cancellationToken);
                    if (reader.NodeType == XmlNodeType.EndElement &&
                        reader.Depth == dataDepth &&
                        reader.LocalName == "Data")
                    {
                        break;
                    }
                }
                else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA && value == null)
                {
                    value = reader.Value;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(name) && value != null)
        {
            AddOrReplaceAttribute(attributes, name, value);
        }
    }

    private static async Task<NtsGeometry?> ParsePointAsync(KmlParseContext context)
    {
        var reader = ElementWithContent(context);
        while (await reader.ReadAsync())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "Point")
                break;

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "coordinates")
            {
                var coords = await ReadBoundedCoordinateTextAsync(reader, context.CancellationToken);
                var coordinates = ParseCoordinates(coords);
                return coordinates.Length > 0
                    ? context.Factory.CreatePoint(coordinates[0])
                    : throw new UnreadableGeometryException("the Point has no coordinates");
            }
        }

        throw new UnreadableGeometryException("the Point has no coordinates");
    }

    private static async Task<NtsGeometry?> ParseLineStringAsync(KmlParseContext context)
    {
        var reader = ElementWithContent(context);
        while (await reader.ReadAsync())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "LineString")
                break;

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "coordinates")
            {
                var coords = await ReadBoundedCoordinateTextAsync(reader, context.CancellationToken);
                var coordinates = ParseCoordinates(coords);
                return coordinates.Length >= 2
                    ? context.Factory.CreateLineString(coordinates)
                    : throw new UnreadableGeometryException("the LineString has fewer than 2 coordinates");
            }
        }

        throw new UnreadableGeometryException("the LineString has no coordinates");
    }

    private static async Task<NtsGeometry?> ParseMultiGeometryAsync(KmlParseContext context, int depth)
    {
        if (depth > MaxMultiGeometryDepth)
        {
            throw new InvalidDataException(
                $"KML MultiGeometry nesting depth exceeds the maximum of {MaxMultiGeometryDepth}.");
        }

        var reader = ElementWithContent(context);
        var geometries = new List<NtsGeometry>();

        while (await reader.ReadAsync())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "MultiGeometry")
                break;

            if (reader.NodeType != XmlNodeType.Element)
                continue;

            NtsGeometry? geometry = reader.LocalName switch
            {
                "Point" => await ParsePointAsync(context),
                "LineString" => await ParseLineStringAsync(context),
                "Polygon" => await ParsePolygonAsync(context),
                "MultiGeometry" => await ParseMultiGeometryAsync(context, depth + 1),
                _ => null
            };

            if (geometry != null)
            {
                geometries.Add(geometry);
            }
        }

        return geometries.Count == 0 ? null : context.Factory.BuildGeometry(geometries);
    }

    private static async Task<NtsGeometry?> ParsePolygonAsync(KmlParseContext context)
    {
        var reader = ElementWithContent(context);
        LinearRing? outerRing = null;
        var innerRings = new List<LinearRing>();

        while (await reader.ReadAsync())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "Polygon")
                break;

            if (reader.NodeType == XmlNodeType.Element)
            {
                if (reader.LocalName == "outerBoundaryIs")
                {
                    outerRing = await ParseBoundaryAsync(context, "outerBoundaryIs");
                }
                else if (reader.LocalName == "innerBoundaryIs")
                {
                    if (innerRings.Count >= BoundedXmlCoordinateTextReader.MaxPolygonRings)
                    {
                        throw new InvalidDataException(
                            $"KML polygon interior ring count exceeds the maximum of {BoundedXmlCoordinateTextReader.MaxPolygonRings:N0}.");
                    }

                    var ring = await ParseBoundaryAsync(context, "innerBoundaryIs");
                    if (ring != null)
                        innerRings.Add(ring);
                }
            }
        }

        return outerRing != null
            ? context.Factory.CreatePolygon(outerRing, innerRings.ToArray())
            : throw new UnreadableGeometryException("the Polygon has no outer boundary");
    }

    private static async Task<LinearRing?> ParseBoundaryAsync(KmlParseContext context, string boundaryName)
    {
        var reader = context.Reader;
        if (reader.IsEmptyElement)
        {
            return null;
        }

        while (await reader.ReadAsync())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == boundaryName)
                break;

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "coordinates")
            {
                var coords = await ReadBoundedCoordinateTextAsync(reader, context.CancellationToken);
                var coordinates = EnsureClosedRing(ParseCoordinates(coords));
                return coordinates.Length >= 4
                    ? context.Factory.CreateLinearRing(coordinates)
                    : throw new UnreadableGeometryException($"a Polygon {boundaryName} ring has fewer than 4 coordinates");
            }
        }
        return null;
    }

    // A self-closing geometry element has no end tag; reading on would take the next placemark's coordinates.
    private static XmlReader ElementWithContent(KmlParseContext context)
        => context.Reader.IsEmptyElement
            ? throw new UnreadableGeometryException($"the {context.Reader.LocalName} element is empty")
            : context.Reader;

    private static Task<string> ReadBoundedCoordinateTextAsync(
        XmlReader reader,
        CancellationToken cancellationToken)
        => BoundedXmlCoordinateTextReader.ReadElementTextAsync(reader, FormatLabel, cancellationToken);

    private static Coordinate[] EnsureClosedRing(Coordinate[] coordinates)
    {
        if (coordinates.Length < 2 || coordinates[0].Equals2D(coordinates[^1]))
        {
            return coordinates;
        }

        var closed = new Coordinate[coordinates.Length + 1];
        Array.Copy(coordinates, closed, coordinates.Length);
        closed[coordinates.Length] = coordinates[0].Copy();
        return closed;
    }

    private static Coordinate[] ParseCoordinates(string coordsString)
    {
        BoundedXmlCoordinateTextReader.EnsureCoordinateLength(coordsString, FormatLabel);
        var parts = CommaSpacing().Replace(coordsString.Trim(), ",").Split(_coordinateSeparators, StringSplitOptions.RemoveEmptyEntries);
        BoundedXmlCoordinateTextReader.EnsureVertexCount(parts.Length, FormatLabel);

        return parts
            .Select(part => ParseCoordinateTuple(part)
                ?? throw new UnreadableGeometryException("a coordinate tuple is not a longitude,latitude[,altitude] number list"))
            .ToArray();
    }

    private static Coordinate? ParseCoordinateTuple(string part)
    {
        var components = part.Split(',');
        if (components.Length >= 2 &&
            double.TryParse(components[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) &&
            double.TryParse(components[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) &&
            double.IsFinite(lon) &&
            double.IsFinite(lat))
        {
            if (components.Length >= 3)
            {
                if (!double.TryParse(components[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var altitude) ||
                    !double.IsFinite(altitude))
                {
                    return null;
                }

                return new CoordinateZ(lon, lat, altitude);
            }

            return new Coordinate(lon, lat);
        }

        return null;
    }

    private static void AddOrReplaceAttribute(AttributesTable attributes, string name, object? value)
    {
        if (attributes.Exists(name))
        {
            attributes.DeleteAttribute(name);
        }

        attributes.Add(name, value);
    }
}
