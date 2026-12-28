// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Infrastructure.Xml;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Styling.Sld;

namespace Honua.Server.Features.Styling;

internal sealed partial class OgcStyleProjection
{
    private static OgcStylesheet DeriveSld(
        string mapLibreJson,
        MetadataV2Object resource,
        int storageLayerId,
        OgcStyleEncoding encoding)
    {
        var layerName = string.IsNullOrWhiteSpace(resource.Metadata.Name)
            ? $"layer-{storageLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            : resource.Metadata.Name;

        return DeriveSldFromMapLibre(mapLibreJson, layerName, encoding);
    }

    private static OgcStylesheet DeriveSldFromMapLibre(
        string mapLibreJson,
        string layerName,
        OgcStyleEncoding encoding)
    {
        if (string.IsNullOrWhiteSpace(layerName))
        {
            layerName = "style";
        }

        MapLibreStyleLayer[] layers;
        var skippedDiagnostics = new List<string>();
        using (var document = JsonDocument.Parse(mapLibreJson))
        {
            layers = !document.RootElement.TryGetProperty("layers", out var layersElement)
                || layersElement.ValueKind != JsonValueKind.Array
                ? Array.Empty<MapLibreStyleLayer>()
                : DeserializeSupportedSldLayers(layersElement, skippedDiagnostics);
        }

        var export = MapLibreToSldConverter.Export(layers, layerName);
        var sldXml = export.SldXml;
        var diagnostics = FormatSldDiagnostics(skippedDiagnostics, export.Diagnostics);

        if (encoding == OgcStyleEncoding.Sld11)
        {
            sldXml = RewriteToSld11(sldXml);
            return new OgcStylesheet(sldXml, OgcStyleMediaTypes.Sld11, OgcStyleEncoding.Sld11)
            {
                Diagnostics = diagnostics
            };
        }

        return new OgcStylesheet(sldXml, OgcStyleMediaTypes.Sld10, OgcStyleEncoding.Sld10)
        {
            Diagnostics = diagnostics
        };
    }

    internal static string RewriteToSld11(string sldXml)
    {
        try
        {
            var document = RemoteXmlDocumentParser.ParseProhibitingDtd(sldXml);
            if (document.Root is { } root)
            {
                root.SetAttributeValue("version", "1.1.0");
                root.SetAttributeValue(System.Xml.Linq.XNamespace.Xmlns + "se", SldNamespaces.Se);

                foreach (var element in root.Descendants().ToArray())
                {
                    if (element.Name.NamespaceUri() != SldNamespaces.Sld)
                    {
                        continue;
                    }

                    switch (element.Name.LocalName)
                    {
                        case "StyledLayerDescriptor":
                        case "NamedLayer":
                        case "UserStyle":
                            break;
                        case "CssParameter":
                            element.Name = SldNamespaces.SeNs + "SvgParameter";
                            break;
                        case "Title":
                            element.ReplaceWith(
                                new System.Xml.Linq.XElement(
                                    SldNamespaces.SeNs + "Description",
                                    new System.Xml.Linq.XElement(SldNamespaces.SeNs + "Title", element.Value)));
                            break;
                        default:
                            element.Name = element.Name.RenamedTo(element.Name.LocalName, SldNamespaces.Se);
                            break;
                    }
                }
            }

            return document.Declaration + Environment.NewLine + XmlDocumentSerializer.SerializeIndented(document);
        }
        catch (System.Xml.XmlException)
        {
            // The exporter always produces well-formed XML; fall back to the original
            // document rather than failing the request if parsing ever regresses.
            return sldXml;
        }
    }
}
