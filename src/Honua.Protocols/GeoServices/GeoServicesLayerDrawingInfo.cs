// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices;

// The drawingInfo FeatureServer and MapServer advertise for a layer: its saved presentation, else the
// drawingInfo encoding of an associated style, else a simple renderer drawn with the default symbol.
// Clients read it to draw and to build legends, so every renderable layer carries one.
internal static class GeoServicesLayerDrawingInfo
{
    private const string DrawingInfoEncoding = "esri-drawing-info";
    private static readonly int[] DefaultSymbolRgb = [45, 105, 165];
    private const int DefaultFillAlpha = 64;

    // A renderer that names a field withheld from the caller is replaced by the default renderer.
    public static JsonElement? ResolveVisible(
        MetadataV2Object resource,
        MetadataV2Object schemaResource,
        MetadataV2GraphSnapshot snapshot)
        => GeoServicesWithheldFields.WithoutWithheldReferences(ResolveAuthored(resource, snapshot), schemaResource)
            ?? BuildDefault(resource);

    public static Dictionary<string, object?> BuildDefaultSymbol(MetadataV2GeometryType geometryType)
        => RendererSymbols.Build(geometryType, DefaultSymbolRgb, DefaultFillAlpha);

    // The layer's own drawingInfo, without the default renderer a layer that has none advertises.
    public static JsonElement? ResolveAuthored(MetadataV2Object resource, MetadataV2GraphSnapshot snapshot)
    {
        if (TryGetSavedPresentation(resource, out var savedPresentation))
        {
            return savedPresentation;
        }

        foreach (var styleResourceId in resource.StyleResourceIds ?? Array.Empty<string>())
        {
            if (!snapshot.Index.ResourcesById.TryGetValue(styleResourceId, out var styleResource)
                || styleResource.Type != MetadataV2ObjectType.Style
                || styleResource.Style is null)
            {
                continue;
            }

            foreach (var encoding in styleResource.Style.Encodings ?? Array.Empty<MetadataV2StyleEncoding>())
            {
                if (string.Equals(encoding.Encoding, DrawingInfoEncoding, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(encoding.Body)
                    && TryParse(encoding.Body, out var drawingInfo))
                {
                    return drawingInfo;
                }
            }
        }

        return null;
    }

    private static JsonElement? BuildDefault(MetadataV2Object resource)
    {
        var geometryType = resource.Spatial?.GeometryType ?? MetadataV2GeometryType.None;
        if (geometryType is MetadataV2GeometryType.None or MetadataV2GeometryType.Unknown)
        {
            return null;
        }

        var drawingInfo = new Dictionary<string, object?>
        {
            ["renderer"] = new Dictionary<string, object?>
            {
                ["type"] = "simple",
                ["symbol"] = BuildDefaultSymbol(geometryType),
                ["label"] = string.Empty,
                ["description"] = string.Empty,
            },
            ["transparency"] = 0,
            ["labelingInfo"] = null,
        };

        return JsonSerializer.SerializeToElement(drawingInfo, FeatureServerJsonContext.Default.DictionaryStringObject);
    }

    private static bool TryGetSavedPresentation(MetadataV2Object resource, out JsonElement drawingInfo)
    {
        if (resource.Extensions is not null
            && (resource.Extensions.TryGetValue("geoservices:drawingInfo", out drawingInfo)
                || resource.Extensions.TryGetValue("drawingInfo", out drawingInfo))
            && drawingInfo.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            return true;
        }

        drawingInfo = default;
        return false;
    }

    private static bool TryParse(string json, out JsonElement element)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            element = document.RootElement.Clone();
            return element.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
        }
        catch (JsonException)
        {
            element = default;
            return false;
        }
    }
}
