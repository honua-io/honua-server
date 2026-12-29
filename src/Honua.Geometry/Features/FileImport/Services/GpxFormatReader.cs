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
    internal readonly record struct GpxReaderLimits(long MaxCharactersInDocument, int MaxXmlDepth)
    {
        public ImportLimits Import { get; init; } = ImportLimits.Default;
    }

    internal static readonly GpxReaderLimits DefaultLimits = new(
        BoundedXmlCoordinateTextReader.MaxDocumentCharacters,
        BoundedXmlCoordinateTextReader.MaxXmlDepth);

    internal static IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        CancellationToken cancellationToken)
        => ReadStreamingAsync(stream, DefaultLimits, cancellationToken);

    internal static IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        ImportLimits limits,
        CancellationToken cancellationToken)
        => ReadStreamingAsync(stream, DefaultLimits with { Import = limits }, cancellationToken);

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
                var source = new GpxFeatureSource(reader, geometryFactory, new XmlFeatureBudget(limits.Import, "GPX"));
                var feature = await ReadFeatureAsync(source, cancellationToken);
                if (feature != null)
                {
                    yield return UnreadableSourceFeature.AtIndex(feature, featureIndex++);
                }
            }
        }
    }

    private readonly record struct GpxFeatureSource(XmlReader Reader, GeometryFactory Factory, XmlFeatureBudget Budget);

    private static async Task<IFeature?> ReadFeatureAsync(
        GpxFeatureSource source,
        CancellationToken cancellationToken)
    {
        try
        {
            return source.Reader.LocalName switch
            {
                "wpt" => await ParseWaypointAsync(source, cancellationToken),
                "trk" => await ParseTrackAsync(source, cancellationToken),
                "rte" => await ParseRouteAsync(source, cancellationToken),
                _ => null
            };
        }
        catch (UnreadableGeometryException ex)
        {
            return UnreadableSourceFeature.Unplaced(ex.Message);
        }
    }

    private static async Task<IFeature?> ParseWaypointAsync(
        GpxFeatureSource source,
        CancellationToken cancellationToken)
    {
        var reader = source.Reader;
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
            var contentReader = new WaypointContentReader(subtree, attributes, source.Budget) { GpxNamespace = gpxNamespace };
            elevation = await contentReader.ReadElevationAsync(cancellationToken);
        }

        Coordinate coordinate = elevation.HasValue
            ? new CoordinateZ(position.Longitude, position.Latitude, elevation.Value)
            : new Coordinate(position.Longitude, position.Latitude);
        return new Feature(source.Factory.CreatePoint(coordinate), attributes);
    }

    private sealed class WaypointContentReader(
        XmlReader reader,
        AttributesTable attributes,
        XmlFeatureBudget budget)
    {
        public required string GpxNamespace { get; init; }

        private string? _pendingName;
        private StringBuilder? _pendingText;
        private bool _pendingIsDirectElevation;
        private double? _elevation;

        public async Task<double?> ReadElevationAsync(CancellationToken cancellationToken)
        {
            while (await reader.ReadAsync())
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        HandleElementStart();
                        break;
                    case XmlNodeType.Text:
                    case XmlNodeType.CDATA:
                    case XmlNodeType.SignificantWhitespace:
                        AppendPendingText();
                        break;
                    case XmlNodeType.EndElement:
                        FlushPending();
                        break;
                }
            }

            return _elevation;
        }

        private void HandleElementStart()
        {
            FlushPending();
            var isDirectElevation = reader.Depth == 1
                && reader.NamespaceURI == GpxNamespace
                && reader.LocalName == "ele";

            if (reader.IsEmptyElement)
            {
                if (isDirectElevation && !_elevation.HasValue)
                {
                    _elevation = ParseElevation(string.Empty);
                }

                if (!IsContainerElement(reader.LocalName) && !attributes.Exists(reader.LocalName))
                {
                    budget.AddAttribute(reader.LocalName);
                    attributes.Add(reader.LocalName, string.Empty);
                }

                return;
            }

            budget.AddAttribute(reader.LocalName);
            _pendingName = reader.LocalName;
            _pendingIsDirectElevation = isDirectElevation;
        }

        private void AppendPendingText()
        {
            if (_pendingName != null)
            {
                _pendingText ??= new StringBuilder();
                _pendingText.Append(reader.Value);
                budget.AddText(reader.Value.Length);
            }
        }

        private void FlushPending()
        {
            if (_pendingIsDirectElevation && !_elevation.HasValue)
            {
                _elevation = ParseElevation(_pendingText?.ToString() ?? string.Empty);
            }

            AddPendingAttribute(attributes, _pendingName, _pendingText);
            _pendingName = null;
            _pendingText = null;
            _pendingIsDirectElevation = false;
        }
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
        GpxFeatureSource source,
        CancellationToken cancellationToken) =>
        ParseLineFeatureAsync(source, "trkpt", cancellationToken);

    private static Task<IFeature?> ParseRouteAsync(
        GpxFeatureSource source,
        CancellationToken cancellationToken) =>
        ParseLineFeatureAsync(source, "rtept", cancellationToken);

    private static async Task<IFeature?> ParseLineFeatureAsync(
        GpxFeatureSource source,
        string pointElement,
        CancellationToken cancellationToken)
    {
        var (reader, factory, budget) = source;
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

                        budget.AddVertices(1);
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
                        budget.AddText(subtree.Value.Length);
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

            var text = await ReadBoundedElevationAsync(point, cancellationToken);
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var elevation) ||
                !double.IsFinite(elevation))
            {
                throw new UnreadableGeometryException("a point elevation is not a number");
            }

            coordinate.Z = elevation;
        }

        return coordinate;
    }

    private const int MaxElevationTextLength = 64;

    private static async Task<string> ReadBoundedElevationAsync(XmlReader reader, CancellationToken cancellationToken)
    {
        if (reader.IsEmptyElement)
        {
            return string.Empty;
        }

        var startDepth = reader.Depth;
        var builder = new StringBuilder();
        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == startDepth)
            {
                break;
            }

            if (reader.NodeType == XmlNodeType.Element)
            {
                throw new UnreadableGeometryException("a point elevation is not a number");
            }

            if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
            {
                var chunk = reader.Value;
                if (chunk.Length > MaxElevationTextLength - builder.Length)
                {
                    throw new UnreadableGeometryException("a point elevation is not a number");
                }

                builder.Append(chunk);
            }
        }

        return builder.ToString();
    }

}
