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
    private static readonly string[] SavedPresentationKeys = ["geoservices:drawingInfo", "drawingInfo"];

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
        => SavedPresentation(resource) ?? AssociatedStyleDrawingInfo(resource, snapshot);

    private static JsonElement? AssociatedStyleDrawingInfo(MetadataV2Object resource, MetadataV2GraphSnapshot snapshot)
        => (resource.StyleResourceIds ?? Array.Empty<string>())
            .Select(styleResourceId => snapshot.Index.ResourcesById.GetValueOrDefault(styleResourceId))
            .Where(styleResource => styleResource is { Type: MetadataV2ObjectType.Style, Style: not null })
            .SelectMany(styleResource => styleResource!.Style!.Encodings ?? Array.Empty<MetadataV2StyleEncoding>())
            .Where(encoding => string.Equals(encoding.Encoding, DrawingInfoEncoding, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(encoding.Body))
            .Select(encoding => ParseOrNull(encoding.Body!))
            .FirstOrDefault(drawingInfo => drawingInfo is not null);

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

    private static JsonElement? SavedPresentation(MetadataV2Object resource)
    {
        if (resource.Extensions is not { } extensions)
        {
            return null;
        }

        foreach (var key in SavedPresentationKeys)
        {
            if (extensions.TryGetValue(key, out var drawingInfo)
                && drawingInfo.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                return drawingInfo;
            }
        }

        return null;
    }

    private static JsonElement? ParseOrNull(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var element = document.RootElement.Clone();
            return element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : element;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
