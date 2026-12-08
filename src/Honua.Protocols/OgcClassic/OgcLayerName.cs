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

    internal static OgcLayerName For(MetadataV2Service service, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(resource);
        return new OgcLayerName(
            ToServicePrefix(FirstNonBlank(service.EffectivePublicName, service.Metadata.Id)),
            ToNcName(FirstNonBlank(TrimNamespacePrefix(resource.Metadata.Name), resource.Metadata.Id)));
    }

    private static string ToServicePrefix(string serviceName)
    {
        var prefix = ToNcName(serviceName);
        return ReservedPrefixes.Contains(prefix) || prefix.StartsWith("xml", StringComparison.OrdinalIgnoreCase)
            ? $"_{prefix}"
            : prefix;
    }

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
