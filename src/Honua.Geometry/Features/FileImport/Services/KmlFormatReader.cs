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

    internal const string UnreadablePlacemarkReason = "the placemark could not be read";
    private const int MaxMultiGeometryDepth = 32;

    // Longitude, latitude, altitude and whatever follows them.
    private const int MaxTupleComponents = 4;
    private const string FormatLabel = "KML";

    private static readonly char[] _coordinateSeparators = { ' ', '\n', '\r', '\t' };

    private readonly record struct KmlParseContext(
        XmlReader Reader,
        GeometryFactory Factory,
        CancellationToken CancellationToken)
    {
        public required XmlFeatureBudget Budget { get; init; }

        public KmlPlacemarkAttributes? PlacemarkAttributes { get; init; }
    }

    internal static IAsyncEnumerable<IFeature> ReadStreamingAsync(Stream stream, CancellationToken cancellationToken)
        => ReadStreamingAsync(stream, ImportLimits.Default, cancellationToken);

    internal static async IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        ImportLimits limits,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Whitespace between inline elements in a name or description is part of the text.
        var settings = BoundedXmlCoordinateTextReader.CreateReaderSettings();
        settings.IgnoreWhitespace = false;
        using var reader = XmlReader.Create(stream, settings);
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var placemarkIndex = 0;

        while (await ReadDocumentNodeAsync(reader))
        {
            cancellationToken.ThrowIfCancellationRequested();
            BoundedXmlCoordinateTextReader.EnsureXmlDepth(reader, FormatLabel);

            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Placemark")
            {
                continue;
            }

            var context = new KmlParseContext(reader, factory, cancellationToken) { Budget = new XmlFeatureBudget(limits, FormatLabel) };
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
            return new UnreadableSourceFeature(placemarkIndex, UnreadablePlacemarkReason);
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
        var placemarkAttributes = new KmlPlacemarkAttributes(context.Budget);
        if (reader.IsEmptyElement)
        {
            return new Feature(null, placemarkAttributes.Attributes);
        }

        NtsGeometry? geometry = null;
        var placemarkDepth = reader.Depth;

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
                    case "name" when reader.Depth == placemarkDepth + 1:
                        var name = await KmlElementText.ReadAsync(reader, context.Budget, context.CancellationToken);
                        placemarkAttributes.SetPlacemarkField("name", name);
                        reuseCurrentNode = true;
                        break;
                    case "description" when reader.Depth == placemarkDepth + 1:
                        var desc = await KmlElementText.ReadAsync(reader, context.Budget, context.CancellationToken);
                        placemarkAttributes.SetPlacemarkField("description", desc);
                        reuseCurrentNode = true;
                        break;
                    case "ExtendedData":
                        await ParseExtendedDataAsync(context, placemarkAttributes);
                        break;
                    case "Data":
                        await ParseDataElementAsync(context, placemarkAttributes);
                        break;
                    case "SimpleData":
                        var simpleDataName = reader.GetAttribute("name");
                        var simpleDataValue = await KmlElementText.ReadAsync(reader, context.Budget, context.CancellationToken);
                        if (!string.IsNullOrWhiteSpace(simpleDataName))
                        {
                            placemarkAttributes.AddExtendedDataField(simpleDataName, simpleDataValue);
                        }
                        reuseCurrentNode = true;
                        break;
                    case "Point" or "LineString" or "LinearRing" or "Polygon" or "Track" or "MultiTrack" or "MultiGeometry" or "Model":
                        geometry = await ParseGeometryAsync(context with { PlacemarkAttributes = placemarkAttributes });
                        break;
                }
            }
        }

        return placemarkAttributes.BuildFeature(geometry);
    }

    private static Task<NtsGeometry?> ParseGeometryAsync(KmlParseContext context)
    {
        context.Budget.StartGeometry();
        return context.Reader.LocalName switch
        {
            "Point" => ParsePointAsync(context),
            "LineString" => ParseLineStringAsync(context),
            "LinearRing" => ParseLinearRingAsync(context),
            "Polygon" => ParsePolygonAsync(context),
            "Track" => ParseTrackAsync(context),
            "MultiTrack" => ParseMultiTrackAsync(context),
            "Model" => throw new UnreadableGeometryException("the Model geometry is not supported"),
            _ => ParseMultiGeometryAsync(context, depth: 0)
        };
    }

    private static async Task ParseExtendedDataAsync(KmlParseContext context, KmlPlacemarkAttributes attributes)
    {
        var reader = context.Reader;
        if (reader.IsEmptyElement)
        {
            return;
        }

        // Same hazard as ParsePlacemarkAsync: a SimpleData read leaves the reader on the next node,
        // so consecutive <SimpleData> siblings would drop every other one.
        var reuseCurrentNode = false;
        while (reuseCurrentNode || await reader.ReadAsync())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);
            reuseCurrentNode = false;

            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "ExtendedData")
                break;

            if (reader.NodeType != XmlNodeType.Element)
                continue;

            if (reader.LocalName == "Data")
            {
                await ParseDataElementAsync(context, attributes);
            }
            else if (reader.LocalName == "SimpleData")
            {
                var name = reader.GetAttribute("name");
                var value = await KmlElementText.ReadAsync(reader, context.Budget, context.CancellationToken);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    attributes.AddExtendedDataField(name, value);
                }

                reuseCurrentNode = true;
            }
        }
    }

    private static async Task ParseDataElementAsync(KmlParseContext context, KmlPlacemarkAttributes attributes)
    {
        var reader = context.Reader;
        var name = reader.GetAttribute("name");
        string? value = null;
        var dataDepth = reader.Depth;

        if (!reader.IsEmptyElement)
        {
            while (await reader.ReadAsync())
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                EnsureXmlDepth(reader);

                if (reader.NodeType == XmlNodeType.EndElement &&
                    reader.Depth == dataDepth &&
                    reader.LocalName == "Data")
                {
                    break;
                }

                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "value")
                {
                    value = await KmlElementText.ReadAsync(reader, context.Budget, context.CancellationToken);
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
                    context.Budget.AddText(value.Length);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(name) && value != null)
        {
            attributes.AddExtendedDataField(name, value);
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
                var coordinates = await ReadCoordinatesAsync(context);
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
                var coordinates = await ReadCoordinatesAsync(context);
                return coordinates.Length >= 2
                    ? context.Factory.CreateLineString(coordinates)
                    : throw new UnreadableGeometryException("the LineString has fewer than 2 coordinates");
            }
        }

        throw new UnreadableGeometryException("the LineString has no coordinates");
    }

    private static async Task<NtsGeometry?> ParseLinearRingAsync(KmlParseContext context)
    {
        var reader = ElementWithContent(context);
        while (await reader.ReadAsync())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "LinearRing")
                break;

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "coordinates")
            {
                var coordinates = EnsureClosedRing(await ReadCoordinatesAsync(context));
                return coordinates.Length >= 4
                    ? context.Factory.CreateLineString(coordinates)
                    : throw new UnreadableGeometryException("the LinearRing has fewer than 4 coordinates");
            }
        }

        throw new UnreadableGeometryException("the LinearRing has no coordinates");
    }

    private static async Task<NtsGeometry?> ParseTrackAsync(KmlParseContext context)
    {
        var reader = ElementWithContent(context);
        var trackDepth = reader.Depth;
        var coordinates = new List<Coordinate>();
        while (await reader.ReadAsync())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == trackDepth && reader.LocalName == "Track")
                break;

            if (reader.NodeType != XmlNodeType.Element || reader.Depth != trackDepth + 1)
                continue;

            if (reader.LocalName == "ExtendedData" && context.PlacemarkAttributes is not null)
            {
                await ParseExtendedDataAsync(context, context.PlacemarkAttributes);
                continue;
            }

            if (reader.LocalName == "coord")
            {
                await AppendTrackCoordAsync(context, coordinates);
            }
        }

        return coordinates.Count switch
        {
            0 => null,
            1 => context.Factory.CreatePoint(coordinates[0]),
            _ => context.Factory.CreateLineString([.. coordinates])
        };
    }

    private static async Task AppendTrackCoordAsync(KmlParseContext context, List<Coordinate> coordinates)
    {
        var text = await BoundedXmlCoordinateTextReader.ReadCoordinateTextAsync(
            context.Reader, FormatLabel, context.CancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        context.Budget.EnsureRoomForVertices(1);
        coordinates.Add(ParseTrackCoord(text));
        context.Budget.AddVertices(1);
    }

    private static async Task<NtsGeometry?> ParseMultiTrackAsync(KmlParseContext context)
    {
        var reader = ElementWithContent(context);
        var multiTrackDepth = reader.Depth;
        var tracks = new List<NtsGeometry>();
        while (await reader.ReadAsync())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader);

            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == multiTrackDepth && reader.LocalName == "MultiTrack")
                break;

            if (reader.NodeType != XmlNodeType.Element || reader.Depth != multiTrackDepth + 1)
                continue;

            if (reader.LocalName == "ExtendedData" && context.PlacemarkAttributes is not null)
            {
                await ParseExtendedDataAsync(context, context.PlacemarkAttributes);
                continue;
            }

            if (reader.LocalName == "Track" && await ParseTrackAsync(context) is { } track)
            {
                tracks.Add(track);
            }
        }

        return tracks.Count == 0 ? null : context.Factory.BuildGeometry(tracks);
    }

    private static Coordinate ParseTrackCoord(string text)
    {
        var parts = text.Trim().Split(_coordinateSeparators, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is >= 2 and <= MaxTupleComponents &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) &&
            double.IsFinite(lon) &&
            double.IsFinite(lat))
        {
            if (parts.Length >= 3)
            {
                return double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var alt) && double.IsFinite(alt)
                    ? new CoordinateZ(lon, lat, alt)
                    : throw new UnreadableGeometryException("a Track coord altitude is not a finite number");
            }

            return new Coordinate(lon, lat);
        }

        throw new UnreadableGeometryException("a Track coord is not a longitude latitude [altitude] list");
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

            var geometry = await ParseMultiGeometryChildAsync(context, depth);
            if (geometry != null)
            {
                geometries.Add(geometry);
            }
        }

        return geometries.Count == 0 ? null : context.Factory.BuildGeometry(geometries);
    }

    private static Task<NtsGeometry?> ParseMultiGeometryChildAsync(KmlParseContext context, int depth)
        => context.Reader.LocalName switch
        {
            "Point" => ParsePointAsync(context),
            "LineString" => ParseLineStringAsync(context),
            "LinearRing" => ParseLinearRingAsync(context),
            "Polygon" => ParsePolygonAsync(context),
            "Track" => ParseTrackAsync(context),
            "MultiTrack" => ParseMultiTrackAsync(context),
            "MultiGeometry" => ParseMultiGeometryAsync(context, depth + 1),
            "Model" => throw new UnreadableGeometryException("the Model geometry is not supported"),
            _ => Task.FromResult<NtsGeometry?>(null)
        };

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
        context.Budget.AddRing();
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
                var coordinates = EnsureClosedRing(await ReadCoordinatesAsync(context));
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

    private static async Task<Coordinate[]> ReadCoordinatesAsync(KmlParseContext context)
    {
        var text = await BoundedXmlCoordinateTextReader.ReadCoordinateTextAsync(context.Reader, FormatLabel, context.CancellationToken);
        context.Budget.EnsureRoomForVertices(BoundedXmlCoordinateTextReader.CountSpacedTuples(text));
        var coordinates = ParseCoordinates(text);
        context.Budget.AddVertices(coordinates.Length);
        return coordinates;
    }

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
        var parts = CommaSpacing().Replace(coordsString.Trim(), ",").Split(_coordinateSeparators, StringSplitOptions.RemoveEmptyEntries);
        return parts
            .Select(part => ParseCoordinateTuple(part)
                ?? throw new UnreadableGeometryException("a coordinate tuple is not a longitude,latitude[,altitude] number list"))
            .ToArray();
    }

    private static Coordinate? ParseCoordinateTuple(string part)
    {
        var components = part.Split(',', MaxTupleComponents);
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

    private sealed class KmlPlacemarkAttributes(XmlFeatureBudget budget)
    {
        private readonly HashSet<string> _placemarkFields = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _renamedFields = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _usedNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _nextSuffixes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _extendedDataKeys = new(StringComparer.OrdinalIgnoreCase);
        private List<(string SourceName, string RenamedName)>? _collisions;

        public AttributesTable Attributes { get; } = new();

        public void SetPlacemarkField(string name, object? value)
        {
            _placemarkFields.Add(name);
            if (_extendedDataKeys.Remove(name, out var existingKey) && Attributes.Exists(existingKey))
            {
                var movedValue = Attributes[existingKey];
                Attributes.DeleteAttribute(existingKey);
                var renamed = NextExtendedDataName(existingKey);
                AddOrReplace(renamed, movedValue);
                RecordCollision(existingKey, renamed);
            }

            AddOrReplace(name, value);
        }

        public void AddExtendedDataField(string name, object? value)
        {
            if (_placemarkFields.Contains(name) || _renamedFields.Contains(name))
            {
                var renamed = NextExtendedDataName(name);
                AddOrReplace(renamed, value);
                RecordCollision(name, renamed);
                return;
            }

            _extendedDataKeys[name] = name;
            AddOrReplace(name, value);
        }

        public IFeature BuildFeature(NtsGeometry? geometry)
            => _collisions is { Count: > 0 }
                ? new KmlExtendedDataCollisionFeature(geometry, Attributes, _collisions)
                : new Feature(geometry, Attributes);

        private string NextExtendedDataName(string sourceName)
        {
            var stem = "extended_" + sourceName.ToLowerInvariant();
            var candidate = stem;
            var suffix = _nextSuffixes.GetValueOrDefault(stem, 2);
            while (_usedNames.Contains(candidate))
            {
                candidate = stem + "_" + suffix.ToString(CultureInfo.InvariantCulture);
                suffix++;
            }

            _nextSuffixes[stem] = suffix;
            return candidate;
        }

        private void RecordCollision(string sourceName, string renamedName)
        {
            _renamedFields.Add(renamedName);
            _collisions ??= [];
            _collisions.Add((sourceName, renamedName));
        }

        private void AddOrReplace(string name, object? value)
        {
            budget.AddAttribute(name);
            _usedNames.Add(name);
            if (Attributes.Exists(name))
            {
                Attributes.DeleteAttribute(name);
            }

            Attributes.Add(name, value);
        }
    }
}
