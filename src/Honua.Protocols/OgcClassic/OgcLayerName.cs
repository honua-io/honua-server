// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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
        var datasets = snapshot.Index.PublicationsByService[service.Metadata.Id]
            .Select(snapshot.ResolveResource)
            .OfType<MetadataV2Object>();
        return ForDatasets(service, datasets);
    }

    // Names are unique within a service: datasets whose names reduce to the same layer part all
    // append their dataset id, so no dataset keeps a name another dataset also claims.
    internal static IReadOnlyDictionary<string, OgcLayerName> ForDatasets(
        MetadataV2Service service,
        IEnumerable<MetadataV2Object> datasets)
    {
        ArgumentNullException.ThrowIfNull(datasets);
        var servicePart = ServicePrefix(service);
        return WithUniqueNames(
            datasets.DistinctBy(static dataset => dataset.Metadata.Id, StringComparer.Ordinal),
            static dataset => dataset.Metadata.Id,
            LayerPartOf)
            .ToDictionary(static named => named.Key, named => new OgcLayerName(servicePart, named.Value), StringComparer.Ordinal);
    }

    // WFS serves every service from one endpoint, so its namespace prefixes must also be unique
    // across services; services whose names reduce to the same prefix append their service id.
    internal static IReadOnlyDictionary<string, string> UniqueServicePrefixes(IEnumerable<MetadataV2Service> services)
        => WithUniqueNames(
            services.DistinctBy(static service => service.Metadata.Id, StringComparer.Ordinal),
            static service => service.Metadata.Id,
            ServicePrefix);

    internal static string ServicePrefix(MetadataV2Service service)
    {
        ArgumentNullException.ThrowIfNull(service);
        var prefix = ToNcName(FirstNonBlank(service.EffectivePublicName, service.Metadata.Id));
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
        var name = new StringBuilder(value.Length + 1);
        foreach (var character in value.Trim())
        {
            name.Append(XmlConvert.IsNCNameChar(character) ? character : '_');
        }

        if (name.Length == 0 || !XmlConvert.IsStartNCNameChar(name[0]))
        {
            name.Insert(0, '_');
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
}
