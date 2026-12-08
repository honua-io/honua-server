// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Xml;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.Ogc.Classic;

// WMS, WMTS and WFS all name a layer "<service>:<layer>". Both parts are XML NCNames because WFS
// binds the service part as the namespace prefix of the feature type.
internal readonly record struct OgcLayerName(string ServicePart, string LayerPart)
{
    private static readonly HashSet<string> ReservedPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "fes", "gml", "honua", "ogc", "ows", "se", "sld", "wfs", "wms", "wmts", "xlink", "xs", "xsd", "xsi"
    };

    public string Qualified => $"{ServicePart}:{LayerPart}";

    internal static IReadOnlyDictionary<string, OgcLayerName> ForService(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(service);
        var layers = snapshot.Index.PublicationsByService[service.Metadata.Id]
            .Select(publication => (Publication: publication, Dataset: snapshot.ResolveResource(publication)))
            .Where(static layer => layer.Dataset is not null)
            .Select(static layer => new OgcPublishedLayer(layer.Publication, layer.Dataset!));
        return ForPublications(service, layers);
    }

    // Names are unique within a service and keyed by publication id. A dataset's publications that
    // share a service-local identifier (its feature, map and STAC publications) are one layer; a
    // dataset published under several identifiers is one layer per identifier, each named with its
    // identifier. Layers whose names still collide all append their layer key.
    internal static IReadOnlyDictionary<string, OgcLayerName> ForPublications(
        MetadataV2Service service,
        IEnumerable<OgcPublishedLayer> publications)
    {
        ArgumentNullException.ThrowIfNull(publications);
        var servicePart = ServicePrefix(service);
        var layers = publications
            .DistinctBy(static published => published.Publication.Metadata.Id, StringComparer.Ordinal)
            .GroupBy(static published => published.Dataset.Metadata.Id, StringComparer.Ordinal)
            .SelectMany(LayersOfDataset)
            .ToArray();
        var names = WithUniqueNames(layers, static layer => layer.Key, static layer => layer.ReadableName);
        return layers
            .SelectMany(layer => layer.LayerIds.Select(layerId => (LayerId: layerId, layer.Key)))
            .ToDictionary(
                static named => named.LayerId,
                named => new OgcLayerName(servicePart, names[named.Key]),
                StringComparer.Ordinal);
    }

    // STAC collection publications join the dataset's first layer: they never add one of their own
    // unless the dataset has no other publication.
    private static IEnumerable<NamedLayer> LayersOfDataset(IGrouping<string, OgcPublishedLayer> publications)
    {
        var layerPart = LayerPartOf(publications.First().Dataset);
        var nonStac = publications.Where(static published => !IsStacCollection(published.Publication)).ToArray();
        var byIdentifier = (nonStac.Length > 0 ? nonStac : publications.ToArray())
            .GroupBy(static published => ServiceLocalIdentifier(published.Publication), StringComparer.Ordinal)
            .OrderByDescending(static layer => layer.Any(static published => published.Publication.IsPrimary))
            .ThenBy(static layer => layer.Key, StringComparer.Ordinal)
            .ToArray();
        var joiningStac = publications.Except(byIdentifier.SelectMany(static layer => layer))
            .Select(static published => published.Publication.Metadata.Id);
        if (byIdentifier.Length == 1)
        {
            return [new NamedLayer(publications.Key, layerPart, publications.Select(static published => published.Publication.Metadata.Id).ToArray())];
        }

        return byIdentifier.Select((layer, index) => new NamedLayer(
            $"{publications.Key}_{layer.Key}",
            $"{layerPart}_{NameCharacters(layer.Key)}",
            layer.Select(static published => published.Publication.Metadata.Id)
                .Concat(index == 0 ? joiningStac : Enumerable.Empty<string>())
                .ToArray()));
    }

    private static bool IsStacCollection(MetadataV2Layer publication)
        => publication.LayerTypeValue.Value == MetadataV2LayerType.StacCollection;

    private static string ServiceLocalIdentifier(MetadataV2Layer publication)
        => FirstNonBlank(
            publication.Identifier?.Value,
            publication.ServiceLocalId ?? publication.LayerIndex?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);

    // WFS serves every service from one endpoint, so its namespace prefixes must also be unique across
    // services. Services that share a name are one logical service (the compatibility feature and OGC
    // pair) and share its prefix; differently named services whose names reduce to the same prefix
    // append the service id.
    internal static IReadOnlyDictionary<string, string> UniqueServicePrefixes(IEnumerable<MetadataV2Service> services)
    {
        var byName = services
            .DistinctBy(static service => service.Metadata.Id, StringComparer.Ordinal)
            .GroupBy(ServiceName, StringComparer.Ordinal)
            .ToArray();
        var prefixes = WithUniqueNames(byName, RepresentativeId, static group => ServicePrefix(group.First()));
        return byName
            .SelectMany(group => group.Select(service => (service.Metadata.Id, Prefix: prefixes[RepresentativeId(group)])))
            .ToDictionary(static named => named.Id, static named => named.Prefix, StringComparer.Ordinal);
    }

    private static string RepresentativeId(IGrouping<string, MetadataV2Service> sameName)
        => sameName.Select(static service => service.Metadata.Id).Min(StringComparer.Ordinal)!;

    private static string ServiceName(MetadataV2Service service)
        => FirstNonBlank(service.EffectivePublicName, service.Metadata.Id);

    internal static string ServicePrefix(MetadataV2Service service)
    {
        ArgumentNullException.ThrowIfNull(service);
        var prefix = ToNcName(ServiceName(service));
        return ReservedPrefixes.Contains(prefix) || prefix.StartsWith("xml", StringComparison.OrdinalIgnoreCase)
            ? $"_{prefix}"
            : prefix;
    }

    private static Dictionary<string, string> WithUniqueNames<T>(
        IEnumerable<T> items,
        Func<T, string> idOf,
        Func<T, string> readableNameOf)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var sameName in items.GroupBy(readableNameOf, StringComparer.Ordinal))
        {
            var collides = sameName.Skip(1).Any();
            foreach (var item in sameName)
            {
                var id = idOf(item);
                names[id] = collides ? $"{sameName.Key}_{ToNcName(id)}" : sameName.Key;
            }
        }

        return names;
    }

    private static string LayerPartOf(MetadataV2Object dataset)
        => ToNcName(FirstNonBlank(TrimNamespacePrefix(dataset.Metadata.Name), dataset.Metadata.Id));

    private static string ToNcName(string value)
    {
        var name = NameCharacters(value);
        return name.Length == 0 || !XmlConvert.IsStartNCNameChar(name[0]) ? $"_{name}" : name;
    }

    private static string NameCharacters(string value)
    {
        var name = new StringBuilder(value.Length);
        foreach (var character in value.Trim())
        {
            name.Append(XmlConvert.IsNCNameChar(character) ? character : '_');
        }

        return name.ToString();
    }

    private static string FirstNonBlank(string? preferred, string fallback)
        => string.IsNullOrWhiteSpace(preferred) ? fallback : preferred;

    private static string? TrimNamespacePrefix(string? name)
    {
        if (name is null)
        {
            return null;
        }

        var trimmed = name.Trim();
        var separatorIndex = trimmed.LastIndexOf(':');
        return separatorIndex >= 0 && separatorIndex < trimmed.Length - 1
            ? trimmed[(separatorIndex + 1)..]
            : trimmed;
    }

    private sealed record NamedLayer(string Key, string ReadableName, IReadOnlyList<string> LayerIds);
}

internal readonly record struct OgcPublishedLayer(MetadataV2Layer Publication, MetadataV2Object Dataset);
