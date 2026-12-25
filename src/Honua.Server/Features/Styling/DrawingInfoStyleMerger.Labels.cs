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

        ApplyLabelLayerUpdates(new LabelUpdateContext
        {
            Documents = docs,
            ExistingIndices = existingLabelIndices,
            ConvertedLabels = convertedLabels,
            PrimarySource = primarySource,
            PrimarySourceLayer = primarySourceLayer,
        });

        if (convertedLabels.Count > 0 && docs.ExistingRoot["glyphs"] is null && docs.ConvertedRoot["glyphs"] is { } glyphs)
        {
            docs.ExistingRoot["glyphs"] = glyphs.DeepClone();
        }
    }

    private sealed record LabelUpdateContext
    {
        public required MergeDocuments Documents { get; init; }

        public required List<int> ExistingIndices { get; init; }

        public required List<JsonObject> ConvertedLabels { get; init; }

        public string? PrimarySource { get; init; }

        public string? PrimarySourceLayer { get; init; }
    }

    private static void ApplyLabelLayerUpdates(LabelUpdateContext context)
    {
        var existingLayers = context.Documents.ExistingLayers;
        var pairCount = Math.Min(context.ExistingIndices.Count, context.ConvertedLabels.Count);
        for (var i = 0; i < pairCount; i++)
        {
            if (existingLayers[context.ExistingIndices[i]] is JsonObject existingLabel)
            {
                MergePaintKeys(existingLabel, context.ConvertedLabels[i], LabelPaintKeys);
                MergeLayoutKeys(existingLabel, context.ConvertedLabels[i], LabelLayoutKeys);
            }
        }

        if (context.ConvertedLabels.Count > context.ExistingIndices.Count)
        {
            var insertAt = context.ExistingIndices.Count > 0
                ? context.ExistingIndices[^1] + 1
                : existingLayers.Count;
            for (var i = pairCount; i < context.ConvertedLabels.Count; i++)
            {
                if (context.ConvertedLabels[i].DeepClone() is JsonObject extraLabel)
                {
                    ApplySourceBinding(extraLabel, context.PrimarySource, context.PrimarySourceLayer);
                    existingLayers.Insert(insertAt++, extraLabel);
                }
            }
        }
        else if (context.ExistingIndices.Count > context.ConvertedLabels.Count)
        {
            for (var i = context.ExistingIndices.Count - 1; i >= pairCount; i--)
            {
                existingLayers.RemoveAt(context.ExistingIndices[i]);
            }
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
