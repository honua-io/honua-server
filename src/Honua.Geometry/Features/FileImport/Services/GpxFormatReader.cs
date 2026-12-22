// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml;
using Honua.Core.Features.Infrastructure.Validation;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.FileImport.Services;

internal static class GpxFormatReader
{
    internal readonly record struct GpxReaderLimits(long MaxCharactersInDocument, int MaxXmlDepth);

    internal static readonly GpxReaderLimits DefaultLimits = new(
        BoundedXmlCoordinateTextReader.MaxDocumentCharacters,
        BoundedXmlCoordinateTextReader.MaxXmlDepth);

    internal static IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        CancellationToken cancellationToken)
        => ReadStreamingAsync(stream, DefaultLimits, cancellationToken);

    internal static async IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        GpxReaderLimits limits,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxCharactersInDocument, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(limits.MaxXmlDepth, 1);

        var settings = BoundedXmlCoordinateTextReader.CreateReaderSettings();
        settings.MaxCharactersInDocument = limits.MaxCharactersInDocument;

        using var innerReader = XmlReader.Create(stream, settings);
        var xmlLimits = new XmlReaderLimits(
            limits.MaxXmlDepth,
            int.MaxValue,
            BoundedDepthXmlReader.DefaultMaxNamespaceDeclarations);
        using var reader = new BoundedDepthXmlReader(innerReader, xmlLimits);
        var geometryFactory = new GeometryFactory(new PrecisionModel(), 4326);
        var featureIndex = 0;

        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (reader.NodeType == XmlNodeType.Element)
            {
                var feature = await ReadFeatureAsync(reader, geometryFactory, cancellationToken);
                if (feature != null)
                {
                    yield return UnreadableSourceFeature.AtIndex(feature, featureIndex++);
                }
            }
        }
    }

    private static async Task<IFeature?> ReadFeatureAsync(
        XmlReader reader,
        GeometryFactory factory,
        CancellationToken cancellationToken)
    {
        try
        {
            return reader.LocalName switch
            {
                "wpt" => await ParseWaypointAsync(reader, factory, cancellationToken),
                "trk" => await ParseTrackAsync(reader, factory, cancellationToken),
                "rte" => await ParseRouteAsync(reader, factory, cancellationToken),
                _ => null
            };
        }
        catch (UnreadableGeometryException ex)
        {
            return UnreadableSourceFeature.Unplaced(ex.Message);
        }
    }

    private static async Task<IFeature?> ParseWaypointAsync(
        XmlReader reader,
        GeometryFactory factory,
        CancellationToken cancellationToken)
    {
        if (ReadLatLon(reader) is not { } position)
        {
            return UnreadableSourceFeature.Unplaced("the waypoint's lat or lon attribute is missing or not a number");
        }

        var gpxNamespace = reader.NamespaceURI;
        var attributes = new AttributesTable();
        double? elevation;

        using (var subtree = reader.ReadSubtree())
        {
            await subtree.ReadAsync();
            elevation = await ReadWaypointContentAsync(subtree, gpxNamespace, attributes, cancellationToken);
        }

        Coordinate coordinate = elevation.HasValue
            ? new CoordinateZ(position.Longitude, position.Latitude, elevation.Value)
            : new Coordinate(position.Longitude, position.Latitude);
        return new Feature(factory.CreatePoint(coordinate), attributes);
    }

    private static async Task<double?> ReadWaypointContentAsync(
        XmlReader reader,
        string gpxNamespace,
        AttributesTable attributes,
        CancellationToken cancellationToken)
    {
        string? pendingName = null;
        StringBuilder? pendingText = null;
        var pendingIsDirectElevation = false;
        double? elevation = null;

        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();

            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    if (pendingIsDirectElevation && !elevation.HasValue)
                    {
                        elevation = ParseElevation(pendingText?.ToString() ?? string.Empty);
                    }

                    AddPendingAttribute(attributes, pendingName, pendingText);
                    pendingName = null;
                    pendingText = null;
                    pendingIsDirectElevation = false;

                    var isDirectElevation = reader.Depth == 1
                        && reader.NamespaceURI == gpxNamespace
                        && reader.LocalName == "ele";
                    if (reader.IsEmptyElement)
                    {
                        if (isDirectElevation && !elevation.HasValue)
                        {
                            elevation = ParseElevation(string.Empty);
                        }

                        if (!IsContainerElement(reader.LocalName) && !attributes.Exists(reader.LocalName))
                        {
                            attributes.Add(reader.LocalName, string.Empty);
                        }
                    }
                    else
                    {
                        pendingName = reader.LocalName;
                        pendingIsDirectElevation = isDirectElevation;
                    }

                    break;

                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                case XmlNodeType.SignificantWhitespace:
                    if (pendingName != null)
                    {
                        pendingText ??= new StringBuilder();
                        pendingText.Append(reader.Value);
                    }

                    break;

                case XmlNodeType.EndElement:
                    if (pendingIsDirectElevation && !elevation.HasValue)
                    {
                        elevation = ParseElevation(pendingText?.ToString() ?? string.Empty);
                    }

                    AddPendingAttribute(attributes, pendingName, pendingText);
                    pendingName = null;
                    pendingText = null;
                    pendingIsDirectElevation = false;
                    break;
            }
        }

        return elevation;
    }

    private static double ParseElevation(string text)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var elevation)
            || !double.IsFinite(elevation))
        {
            throw new UnreadableGeometryException("a point elevation is not a number");
        }

        return elevation;
    }

    private static async Task ReadLeafAttributesAsync(
        XmlReader reader,
        AttributesTable attributes,
        CancellationToken cancellationToken)
    {
        string? pendingName = null;
        StringBuilder? pendingText = null;

        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();

            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    AddPendingAttribute(attributes, pendingName, pendingText);
                    pendingName = null;
                    pendingText = null;
                    if (reader.IsEmptyElement)
                    {
                        // A self-closing leaf (e.g. <name/>). The <extensions> wrapper carries no
                        // value of its own, so it is never recorded as an attribute.
                        if (!IsContainerElement(reader.LocalName) && !attributes.Exists(reader.LocalName))
                        {
                            attributes.Add(reader.LocalName, string.Empty);
                        }
                    }
                    else
                    {
                        // Candidate leaf. If this turns out to be a container, the next Element
                        // read overwrites pendingName before any Text arrives, so container
                        // wrappers never produce a spurious attribute.
                        pendingName = reader.LocalName;
                    }

                    break;

                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                    if (pendingName != null && !attributes.Exists(pendingName))
                    {
                        pendingText ??= new StringBuilder();
                        pendingText.Append(reader.Value);
                    }

                    break;

                case XmlNodeType.EndElement:
                    AddPendingAttribute(attributes, pendingName, pendingText);
                    pendingName = null;
                    pendingText = null;
                    break;
            }
        }
    }

    private static void AddPendingAttribute(
        AttributesTable attributes,
        string? pendingName,
        StringBuilder? pendingText)
    {
        if (pendingName != null && pendingText != null && !attributes.Exists(pendingName))
        {
            attributes.Add(pendingName, pendingText.ToString());
        }
    }

    private static (double Longitude, double Latitude)? ReadLatLon(XmlReader reader)
        => double.TryParse(reader.GetAttribute("lat"), NumberStyles.Float, CultureInfo.InvariantCulture, out var latitude)
            && double.TryParse(reader.GetAttribute("lon"), NumberStyles.Float, CultureInfo.InvariantCulture, out var longitude)
            && double.IsFinite(latitude) && double.IsFinite(longitude)
                ? (longitude, latitude)
                : null;

    private static bool IsContainerElement(string localName) =>
        string.Equals(localName, "extensions", StringComparison.OrdinalIgnoreCase);

    private static Task<IFeature?> ParseTrackAsync(
        XmlReader reader,
        GeometryFactory factory,
        CancellationToken cancellationToken) =>
        ParseLineFeatureAsync(reader, factory, "trkpt", cancellationToken);

    private static Task<IFeature?> ParseRouteAsync(
        XmlReader reader,
        GeometryFactory factory,
        CancellationToken cancellationToken) =>
        ParseLineFeatureAsync(reader, factory, "rtept", cancellationToken);

    private static async Task<IFeature?> ParseLineFeatureAsync(
        XmlReader reader,
        GeometryFactory factory,
        string pointElement,
        CancellationToken cancellationToken)
    {
        var attributes = new AttributesTable();
        var coordinates = new List<Coordinate>();
        var parts = new List<NetTopologySuite.Geometries.Geometry>();
        var isTrack = pointElement == "trkpt";
        var gpxNamespace = reader.NamespaceURI;
        string? pendingName = null;
        StringBuilder? pendingText = null;
        string? unreadablePoint = null;

        using var subtree = reader.ReadSubtree();
        await subtree.ReadAsync(); // Position on the container root (trk/rte).

        while (await subtree.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();

            switch (subtree.NodeType)
            {
                case XmlNodeType.Element:
                    AddPendingAttribute(attributes, pendingName, pendingText);
                    pendingName = null;
                    pendingText = null;
                    if (isTrack && subtree.Depth == 1 && subtree.NamespaceURI == gpxNamespace && subtree.LocalName == "trkseg")
                    {
                        AddSegment();
                    }
                    else if (subtree.NamespaceURI == gpxNamespace && string.Equals(subtree.LocalName, pointElement, StringComparison.Ordinal))
                    {
                        if (ReadLatLon(subtree) is not { } position)
                        {
                            unreadablePoint ??= $"a {pointElement} lat or lon attribute is missing or not a number";
                            break;
                        }

                        coordinates.Add(await ReadPointCoordinateAsync(subtree, position.Longitude, position.Latitude, cancellationToken));
                    }
                    else if (string.Equals(subtree.LocalName, "name", StringComparison.Ordinal) &&
                             !subtree.IsEmptyElement && !attributes.Exists("name"))
                    {
                        pendingName = "name";
                    }

                    break;

                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                    if (pendingName != null && !attributes.Exists(pendingName))
                    {
                        pendingText ??= new StringBuilder();
                        pendingText.Append(subtree.Value);
                    }

                    break;

                case XmlNodeType.EndElement:
                    if (isTrack && subtree.Depth == 1 && subtree.NamespaceURI == gpxNamespace && subtree.LocalName == "trkseg")
                    {
                        AddSegment();
                    }

                    AddPendingAttribute(attributes, pendingName, pendingText);
                    pendingName = null;
                    pendingText = null;
                    break;
            }
        }

        AddSegment();
        if (unreadablePoint is not null || parts.Count == 0)
        {
            return UnreadableSourceFeature.Unplaced(unreadablePoint ?? $"the {(isTrack ? "track" : "route")} has no points");
        }

        // BuildGeometry keeps homogeneous segments as MultiLineString/MultiPoint and
        // retains isolated samples alongside lines in a GeometryCollection.
        return new Feature(factory.BuildGeometry(parts), attributes);

        void AddSegment()
        {
            if (coordinates.Count == 1)
            {
                parts.Add(factory.CreatePoint(coordinates[0]));
            }
            else if (coordinates.Count >= 2)
            {
                parts.Add(factory.CreateLineString(coordinates.ToArray()));
            }

            coordinates.Clear();
        }
    }

    private static async Task<Coordinate> ReadPointCoordinateAsync(
        XmlReader reader,
        double longitude,
        double latitude,
        CancellationToken cancellationToken)
    {
        var coordinate = new CoordinateZ(longitude, latitude, double.NaN);
        var gpxNamespace = reader.NamespaceURI;
        using var point = reader.ReadSubtree();
        await point.ReadAsync();
        while (await point.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (point.NodeType != XmlNodeType.Element || point.Depth != 1 ||
                point.NamespaceURI != gpxNamespace || point.LocalName != "ele")
            {
                continue;
            }

            var text = await point.ReadElementContentAsStringAsync();
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var elevation) ||
                !double.IsFinite(elevation))
            {
                throw new UnreadableGeometryException("a point elevation is not a number");
            }

            coordinate.Z = elevation;
        }

        return coordinate;
    }

}
