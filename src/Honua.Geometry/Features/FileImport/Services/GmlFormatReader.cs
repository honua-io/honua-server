// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Xml;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Shared.Models;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Core.Features.FileImport.Services;

internal readonly record struct GmlReadOptions(ImportLimits Limits, int? StatedSrid);

internal static partial class GmlFormatReader
{
    internal const string GmlNs3 = "http://www.opengis.net/gml";

    internal const string GmlNs32 = "http://www.opengis.net/gml/3.2";

    private const int MaxGeometryCollectionDepth = 32;
    private const int MaxFeatureMembersScannedForCrs = 100;
    private const string FormatLabel = "GML";
    private const int MaxPositionOrdinates = 3;

    private static readonly char[] _coordinateSeparators = { ' ', '\n', '\r', '\t' };

    private readonly record struct GmlGeometryContext(XmlReader Reader, GeometryFactory Factory, GmlSrs InheritedSrs)
    {
        public required XmlFeatureBudget Budget { get; init; }
    }

    private readonly record struct GmlFeatureSource(XmlReader Reader, GeometryFactory Factory, GmlSrs InheritedSrs)
    {
        public required ImportLimits Limits { get; init; }

        public GmlGeometryContext StartFeature()
            => new(Reader, Factory, InheritedSrs) { Budget = new XmlFeatureBudget(Limits, FormatLabel) };
    }

    private readonly record struct GmlCoordinateQuery(GmlSrs InheritedSrs, string PrimaryTag);

    private readonly record struct GmlCoordinatePayload(string Text, int? Dimension, GmlSrs ElementSrs);

    private static void EnsureXmlDepth(XmlReader reader)
        => BoundedXmlCoordinateTextReader.EnsureXmlDepth(reader, FormatLabel);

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

    internal static IAsyncEnumerable<IFeature> ReadStreamingAsync(Stream stream, CancellationToken cancellationToken)
        => ReadStreamingAsync(stream, ImportLimits.Default, cancellationToken);

    internal static IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream, ImportLimits limits, CancellationToken cancellationToken)
        => ReadStreamingAsync(stream, new GmlReadOptions(limits, StatedSrid: null), cancellationToken);

    internal static async IAsyncEnumerable<IFeature> ReadStreamingAsync(
        Stream stream,
        GmlReadOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var settings = BuildXmlReaderSettings();
        using var reader = XmlReader.Create(stream, settings);
        var geometryFactory = GeometryFactory.Floating;

        // Detect the global srsName on the FeatureCollection element so features without an
        // explicit per-geometry srsName get the right default CRS and axis order.
        var collectionSrs = new GmlSrs(null, false) { StatedSrid = options.StatedSrid };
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
                var source = new GmlFeatureSource(reader, geometryFactory, collectionSrs) { Limits = options.Limits };
                await foreach (var feature in ReadFeatureMemberAsync(source, cancellationToken))
                {
                    yield return UnreadableSourceFeature.AtIndex(feature, featureIndex++);
                }
            }
        }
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
    private static void AddAttribute(AttributesTable attributes, string name, object? value)
    {
        if (!attributes.Exists(name))
        {
            attributes.Add(name, value);
        }
        else if (attributes[name] is List<object?> repeated)
        {
            repeated.Add(value);
        }
        else
        {
            attributes[name] = new List<object?> { attributes[name], value };
        }
    }

    private static AttributesTable WithRepeatedValuesAsArrays(AttributesTable attributes)
    {
        foreach (var name in attributes.GetNames())
        {
            if (attributes[name] is List<object?> repeated)
            {
                attributes[name] = repeated.All(static item => item is null or string)
                    ? repeated.Cast<string?>().ToArray()
                    : repeated.ToArray();
            }
        }

        return attributes;
    }

    private static XmlReaderSettings BuildXmlReaderSettings()
        => BoundedXmlCoordinateTextReader.CreateReaderSettings();
}
