// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json.Nodes;
using Honua.Core.Features.Styling.Domain;

namespace Honua.Server.Features.Styling;

internal static partial class DrawingInfoStyleMerger
{
    private static readonly string[] SymbologyMetadataKeys =
    [
        "honua:geoservicesSymbology",
        "honua:pictureMarkers",
    ];

    private static readonly string[] LabelPaintKeys =
    [
        "text-color",
        "text-opacity",
        "text-halo-color",
        "text-halo-width",
        "text-halo-blur",
    ];

    private static readonly string[] LabelLayoutKeys =
    [
        "text-field",
        "text-size",
        "text-font",
        "text-anchor",
        "text-justify",
        "text-offset",
        "text-transform",
        "text-letter-spacing",
        "text-line-height",
        "text-max-width",
        "text-rotation-alignment",
        "symbol-placement",
    ];

    private static void MergeLabelLayers(MergeDocuments docs)
    {
        var primary = docs.PrimaryLayer ?? docs.ExistingLayers[docs.Selection.PrimaryIndex] as JsonObject;
        var primaryIndex = primary is not null ? docs.ExistingLayers.IndexOf(primary) : docs.Selection.PrimaryIndex;
        var primarySource = GetString(primary?["source"]);
        var primarySourceLayer = GetString(primary?["source-layer"]);

        var existingLabelIndices = FindLabelLayerIndices(new LabelSearchContext
        {
            Layers = docs.ExistingLayers,
            PrimaryIndex = primaryIndex,
            LayerId = docs.Layer.Id,
            PrimarySource = primarySource,
            PrimarySourceLayer = primarySourceLayer,
        });
        var convertedLabels = docs.ConvertedLayers
            .OfType<JsonObject>()
            .Where(layer => IsGeneratedLabelLayer(layer, docs.Layer.Id))
            .ToList();

        var pairCount = Math.Min(existingLabelIndices.Count, convertedLabels.Count);
        for (var i = 0; i < pairCount; i++)
        {
            if (docs.ExistingLayers[existingLabelIndices[i]] is JsonObject existingLabel)
            {
                MergePaintKeys(existingLabel, convertedLabels[i], LabelPaintKeys);
                MergeLayoutKeys(existingLabel, convertedLabels[i], LabelLayoutKeys);
            }
        }

        if (convertedLabels.Count > existingLabelIndices.Count)
        {
            var insertAt = existingLabelIndices.Count > 0
                ? existingLabelIndices[^1] + 1
                : docs.ExistingLayers.Count;
            for (var i = pairCount; i < convertedLabels.Count; i++)
            {
                if (convertedLabels[i].DeepClone() is JsonObject extraLabel)
                {
                    ApplySourceBinding(extraLabel, primarySource, primarySourceLayer);
                    docs.ExistingLayers.Insert(insertAt++, extraLabel);
                }
            }
        }
        else if (existingLabelIndices.Count > convertedLabels.Count)
        {
            for (var i = existingLabelIndices.Count - 1; i >= pairCount; i--)
            {
                docs.ExistingLayers.RemoveAt(existingLabelIndices[i]);
            }
        }

        if (convertedLabels.Count > 0 && docs.ExistingRoot["glyphs"] is null && docs.ConvertedRoot["glyphs"] is { } glyphs)
        {
            docs.ExistingRoot["glyphs"] = glyphs.DeepClone();
        }
    }

    private static void MergePaintKeys(JsonObject existingLayer, JsonObject convertedLayer, string[] managedKeys)
    {
        var existingPaint = existingLayer["paint"] as JsonObject;
        var convertedPaint = convertedLayer["paint"] as JsonObject;
        if (existingPaint is null && convertedPaint is null)
        {
            return;
        }

        var paint = existingPaint ?? [];
        RemoveKeys(paint, managedKeys);
        CopyProperties(convertedPaint, paint);
        SetOrRemoveObject(existingLayer, "paint", paint);
    }

    private static void MergeLayoutKeys(JsonObject existingLayer, JsonObject convertedLayer, string[] managedKeys)
    {
        var existingLayout = existingLayer["layout"] as JsonObject;
        var convertedLayout = convertedLayer["layout"] as JsonObject;
        if (existingLayout is null && convertedLayout is null)
        {
            return;
        }

        var layout = existingLayout ?? [];
        RemoveKeys(layout, managedKeys);
        CopyProperties(convertedLayout, layout);
        SetOrRemoveObject(existingLayer, "layout", layout);
    }

    private sealed record LabelSearchContext
    {
        public required JsonArray Layers { get; init; }

        public required int PrimaryIndex { get; init; }

        public required int LayerId { get; init; }

        public string? PrimarySource { get; init; }

        public string? PrimarySourceLayer { get; init; }
    }

    private static List<int> FindLabelLayerIndices(LabelSearchContext context)
    {
        var generated = new List<int>();
        for (var i = 0; i < context.Layers.Count; i++)
        {
            if (i != context.PrimaryIndex && context.Layers[i] is JsonObject obj && IsGeneratedLabelLayer(obj, context.LayerId))
            {
                generated.Add(i);
            }
        }

        if (generated.Count > 0)
        {
            return generated;
        }

        var matchingSymbol = new List<int>();
        for (var i = 0; i < context.Layers.Count; i++)
        {
            if (i == context.PrimaryIndex || context.Layers[i] is not JsonObject obj)
            {
                continue;
            }

            if (string.Equals(GetString(obj["type"]), "symbol", StringComparison.OrdinalIgnoreCase)
                && obj["layout"] is JsonObject layout
                && layout["text-field"] is not null
                && string.Equals(GetString(obj["source"]), context.PrimarySource, StringComparison.Ordinal)
                && string.Equals(GetString(obj["source-layer"]), context.PrimarySourceLayer, StringComparison.Ordinal))
            {
                matchingSymbol.Add(i);
            }
        }

        return matchingSymbol;
    }

    private static bool IsGeneratedLabelLayer(JsonObject layer, int layerId)
    {
        if (!string.Equals(GetString(layer["type"]), "symbol", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var id = GetString(layer["id"]);
        var prefix = $"layer-{layerId}-label";
        if (string.Equals(id, prefix, StringComparison.Ordinal))
        {
            return true;
        }

        var dashPrefix = $"{prefix}-";
        return id is not null
            && id.StartsWith(dashPrefix, StringComparison.Ordinal)
            && int.TryParse(id.AsSpan(dashPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private static void MergeSymbologyMetadata(JsonObject existingRoot, JsonObject convertedRoot)
    {
        var existingMeta = existingRoot["metadata"] as JsonObject;
        var convertedMeta = convertedRoot["metadata"] as JsonObject;
        if (existingMeta is null && convertedMeta is null)
        {
            return;
        }

        var metadata = existingMeta ?? [];
        foreach (var key in SymbologyMetadataKeys)
        {
            if (convertedMeta is not null && convertedMeta.TryGetPropertyValue(key, out var value))
            {
                metadata[key] = value?.DeepClone();
            }
            else
            {
                metadata.Remove(key);
            }
        }

        SetOrRemoveObject(existingRoot, "metadata", metadata);
    }

    private static void CheckMultipleFilteredPrimaryLayers(
        JsonArray layers,
        int primaryIndex,
        List<UnsupportedSymbolizerInfo> warnings)
    {
        if (layers[primaryIndex] is not JsonObject primary)
        {
            return;
        }

        var primaryType = GetString(primary["type"]);
        var primarySource = GetString(primary["source"]);
        var primarySourceLayer = GetString(primary["source-layer"]);
        var filteredCount = layers.OfType<JsonObject>().Count(obj =>
            string.Equals(GetString(obj["type"]), primaryType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(GetString(obj["source"]), primarySource, StringComparison.Ordinal)
            && string.Equals(GetString(obj["source-layer"]), primarySourceLayer, StringComparison.Ordinal)
            && obj["filter"] is JsonArray);

        if (filteredCount > 1)
        {
            warnings.Add(new UnsupportedSymbolizerInfo
            {
                Code = FilteredLayersCode,
                SymbolizerType = primaryType ?? string.Empty,
                Guidance = "The stored style splits this layer across multiple filtered layers; saving drawingInfo updated only the primary layer."
            });
        }
    }
}
