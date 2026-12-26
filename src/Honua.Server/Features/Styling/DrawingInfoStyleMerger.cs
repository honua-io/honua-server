// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.Styling.Domain;
using GeometryType = Honua.Core.Features.Metadata.Domain.V2.MetadataV2GeometryType;

namespace Honua.Server.Features.Styling;

internal sealed record DrawingInfoStyleMergeRequest
{
    public string? ExistingMapLibreStyleJson { get; init; }

    public required string ConvertedMapLibreStyleJson { get; init; }

    public required JsonElement DrawingInfo { get; init; }

    public required StyleLayerDescriptor Layer { get; init; }
}

internal sealed record DrawingInfoStyleMergeResult(
    string MapLibreStyleJson,
    IReadOnlyList<UnsupportedSymbolizerInfo> Warnings);

// Merges a server-converted GeoServices drawingInfo into an existing MapLibre style so only
// the primary layer, its outline, and submitted label layers change. Unrelated layers,
// zoom ranges, filters, sources, metadata, and unknown JSON members stay untouched.
internal static partial class DrawingInfoStyleMerger
{
    private const string PrimaryMissingCode = "style-merge-primary-missing";
    private const string UnparseableCode = "style-merge-unparseable";
    private const string FilteredLayersCode = "style-merge-filtered-layers";
    private const double NumericEpsilon = 1e-9d;
    private const double TransparencyEpsilon = 0.001d;

    private static readonly Dictionary<string, string[]> RendererPaintKeysByType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fill"] = ["fill-color", "fill-opacity", "fill-outline-color"],
        ["line"] = ["line-color", "line-opacity", "line-width", "line-dasharray"],
        ["circle"] = ["circle-color", "circle-opacity", "circle-radius", "circle-stroke-color", "circle-stroke-width", "circle-stroke-opacity"],
        ["symbol"] = ["icon-opacity", "icon-color", "icon-halo-color", "icon-halo-width", "icon-halo-blur"],
    };

    private static readonly string[] MarkerLayoutKeys =
    [
        "icon-image",
        "icon-size",
        "icon-offset",
        "icon-rotate",
        "icon-allow-overlap",
        "icon-ignore-placement",
    ];

    public static DrawingInfoStyleMergeResult Merge(DrawingInfoStyleMergeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var loaded = LoadMergeInputs(request);
        if (loaded.EarlyResult is not null)
        {
            return loaded.EarlyResult;
        }

        var docs = loaded.Documents!;
        var rendererChanged = HasRendererOrTransparencyChanged(loaded.ExistingJson, request.DrawingInfo, request.Layer);
        var hasSubmittedLabels = HasSubmittedLabels(request.DrawingInfo);
        if (!rendererChanged && !hasSubmittedLabels)
        {
            return new DrawingInfoStyleMergeResult(loaded.ExistingJson, []);
        }

        var warnings = new List<UnsupportedSymbolizerInfo>();
        if (rendererChanged)
        {
            CheckMultipleFilteredPrimaryLayers(docs.ExistingLayers, docs.Selection.PrimaryIndex, warnings);
            MergeRendererAndOutline(docs);
        }

        if (hasSubmittedLabels)
        {
            MergeLabelLayers(docs);
        }

        return new DrawingInfoStyleMergeResult(docs.ExistingRoot.ToJsonString(), warnings);
    }

    private sealed record LoadedMergeInputs
    {
        public string ExistingJson { get; init; } = string.Empty;

        public MergeDocuments? Documents { get; init; }

        public DrawingInfoStyleMergeResult? EarlyResult { get; init; }
    }

    private static LoadedMergeInputs LoadMergeInputs(DrawingInfoStyleMergeRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ExistingMapLibreStyleJson))
        {
            return Early(new DrawingInfoStyleMergeResult(request.ConvertedMapLibreStyleJson, []));
        }

        var existingJson = request.ExistingMapLibreStyleJson!;
        if (ParseStyleObject(existingJson) is not { } existingRoot
            || existingRoot["layers"] is not JsonArray existingLayers)
        {
            return Early(WarningResult(
                request.ConvertedMapLibreStyleJson,
                UnparseableCode,
                "The stored MapLibre style could not be parsed for merging; the converted style replaced it."));
        }

        if (ParseStyleObject(request.ConvertedMapLibreStyleJson) is not { } convertedRoot
            || convertedRoot["layers"] is not JsonArray convertedLayers)
        {
            return Early(new DrawingInfoStyleMergeResult(request.ConvertedMapLibreStyleJson, []));
        }

        return BuildLoadedInputs(new MergeLoadState
        {
            Request = request,
            ExistingJson = existingJson,
            ExistingRoot = existingRoot,
            ConvertedRoot = convertedRoot,
        });
    }

    private sealed record MergeLoadState
    {
        public required DrawingInfoStyleMergeRequest Request { get; init; }

        public required string ExistingJson { get; init; }

        public required JsonObject ExistingRoot { get; init; }

        public required JsonObject ConvertedRoot { get; init; }
    }

    private static LoadedMergeInputs BuildLoadedInputs(MergeLoadState state)
    {
        var existingLayers = (JsonArray)state.ExistingRoot["layers"]!;
        var convertedLayers = (JsonArray)state.ConvertedRoot["layers"]!;
        var selection = SelectExistingLayers(state.ExistingJson, existingLayers, state.Request.Layer);
        if (selection.PrimaryIndex < 0)
        {
            return Early(WarningResult(
                state.Request.ConvertedMapLibreStyleJson,
                PrimaryMissingCode,
                "Could not merge drawingInfo into the stored style because no matching primary layer was found; the converted style replaced it."));
        }

        return new LoadedMergeInputs
        {
            ExistingJson = state.ExistingJson,
            Documents = new MergeDocuments
            {
                ExistingRoot = state.ExistingRoot,
                ExistingLayers = existingLayers,
                ConvertedRoot = state.ConvertedRoot,
                ConvertedLayers = convertedLayers,
                Selection = selection,
                PrimaryLayer = existingLayers[selection.PrimaryIndex] as JsonObject,
                Layer = state.Request.Layer,
            },
        };
    }

    private static LoadedMergeInputs Early(DrawingInfoStyleMergeResult result)
        => new() { EarlyResult = result };

    private static bool HasSubmittedLabels(JsonElement drawingInfo)
        => drawingInfo.ValueKind == JsonValueKind.Object
            && drawingInfo.TryGetProperty("labelingInfo", out var labeling)
            && labeling.ValueKind == JsonValueKind.Array;

    private readonly record struct LayerSelection(int PrimaryIndex, int OutlineIndex);

    private sealed record MergeDocuments
    {
        public required JsonObject ExistingRoot { get; init; }

        public required JsonArray ExistingLayers { get; init; }

        public required JsonObject ConvertedRoot { get; init; }

        public required JsonArray ConvertedLayers { get; init; }

        public required LayerSelection Selection { get; init; }

        public JsonObject? PrimaryLayer { get; init; }

        public required StyleLayerDescriptor Layer { get; init; }
    }

    private static LayerSelection SelectExistingLayers(
        string styleJson,
        JsonArray layers,
        StyleLayerDescriptor descriptor)
    {
        using var document = JsonDocument.Parse(styleJson);
        if (!document.RootElement.TryGetProperty("layers", out var layersElement)
            || layersElement.ValueKind != JsonValueKind.Array
            || !MapLibreToGeoServicesConverter.TrySelectLayers(layersElement, descriptor, out var primary, out var outline))
        {
            return new LayerSelection(-1, -1);
        }

        var primaryIndex = FindLayerIndex(layers, primary);
        var outlineIndex = outline.HasValue ? FindLayerIndex(layers, outline.Value) : -1;
        return new LayerSelection(primaryIndex, outlineIndex);
    }

    private static int FindLayerIndex(JsonArray layers, JsonElement target)
    {
        var targetId = target.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
            ? idElement.GetString()
            : null;
        if (!string.IsNullOrEmpty(targetId))
        {
            for (var i = 0; i < layers.Count; i++)
            {
                if (layers[i] is JsonObject obj && string.Equals(GetString(obj["id"]), targetId, StringComparison.Ordinal))
                {
                    return i;
                }
            }
        }

        using var targetNode = JsonDocument.Parse(target.GetRawText());
        for (var i = 0; i < layers.Count; i++)
        {
            if (layers[i] is JsonObject obj)
            {
                using var candidate = JsonDocument.Parse(obj.ToJsonString());
                if (JsonElementsEqual(candidate.RootElement, targetNode.RootElement))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static void MergeRendererAndOutline(MergeDocuments docs)
    {
        var convertedSelection = SelectExistingLayers(
            docs.ConvertedRoot.ToJsonString(),
            docs.ConvertedLayers,
            docs.Layer with { SourceName = null, SourceLayer = null });
        if (convertedSelection.PrimaryIndex < 0
            || docs.ExistingLayers[docs.Selection.PrimaryIndex] is not JsonObject existingPrimary
            || docs.ConvertedLayers[convertedSelection.PrimaryIndex] is not JsonObject convertedPrimary)
        {
            return;
        }

        var primarySource = GetString(existingPrimary["source"]);
        var primarySourceLayer = GetString(existingPrimary["source-layer"]);
        MergePrimaryLayer(existingPrimary, convertedPrimary);

        if (IsPolygonGeometry(docs.Layer.GeometryType))
        {
            MergeOutlineLayer(
                docs.ExistingLayers,
                docs.ConvertedLayers,
                new OutlineMergeContext
                {
                    PrimaryIndex = docs.Selection.PrimaryIndex,
                    ExistingOutlineIndex = docs.Selection.OutlineIndex,
                    ConvertedOutlineIndex = convertedSelection.OutlineIndex,
                    Source = primarySource,
                    SourceLayer = primarySourceLayer,
                });
        }

        MergeSymbologyMetadata(docs.ExistingRoot, docs.ConvertedRoot);
    }

    private readonly record struct LayerTypeTransition(string OldType, string NewType);

    private static void MergePrimaryLayer(JsonObject existingPrimary, JsonObject convertedPrimary)
    {
        var oldType = GetString(existingPrimary["type"]) ?? string.Empty;
        var newType = GetString(convertedPrimary["type"]) ?? oldType;
        var transition = new LayerTypeTransition(oldType, newType);

        if (!string.Equals(oldType, newType, StringComparison.OrdinalIgnoreCase))
        {
            existingPrimary["type"] = newType;
            MergePaint(existingPrimary, convertedPrimary, transition);
            ReplacePrimaryLayoutForNewType(existingPrimary, convertedPrimary);
            return;
        }

        MergePaint(existingPrimary, convertedPrimary, transition);
        MergePrimaryLayoutKeepingType(existingPrimary, convertedPrimary);
    }

    private static void MergePaint(JsonObject existingLayer, JsonObject convertedLayer, LayerTypeTransition transition)
    {
        var existingPaint = existingLayer["paint"] as JsonObject;
        var convertedPaint = convertedLayer["paint"] as JsonObject;
        if (existingPaint is null && convertedPaint is null)
        {
            return;
        }

        var paint = existingPaint ?? [];
        RemoveKeys(paint, RendererPaintKeysByType.GetValueOrDefault(transition.OldType));
        RemoveKeys(paint, RendererPaintKeysByType.GetValueOrDefault(transition.NewType));
        CopyProperties(convertedPaint, paint);
        SetOrRemoveObject(existingLayer, "paint", paint);
    }

    private static void MergePrimaryLayoutKeepingType(JsonObject existingLayer, JsonObject convertedLayer)
    {
        var existingLayout = existingLayer["layout"] as JsonObject;
        var convertedLayout = convertedLayer["layout"] as JsonObject;
        if (existingLayout is null && convertedLayout is null)
        {
            return;
        }

        var layout = existingLayout ?? [];
        CopyProperties(convertedLayout, layout);
        SetOrRemoveObject(existingLayer, "layout", layout);
    }

    private static void ReplacePrimaryLayoutForNewType(JsonObject existingLayer, JsonObject convertedLayer)
    {
        var existingLayout = existingLayer["layout"] as JsonObject;
        var convertedLayout = convertedLayer["layout"] as JsonObject;
        if (existingLayout is null && convertedLayout is null)
        {
            return;
        }

        var layout = existingLayout ?? [];
        RemoveKeys(layout, MarkerLayoutKeys);
        CopyProperties(convertedLayout, layout);
        SetOrRemoveObject(existingLayer, "layout", layout);
    }

    private sealed record OutlineMergeContext
    {
        public required int PrimaryIndex { get; init; }

        public required int ExistingOutlineIndex { get; init; }

        public required int ConvertedOutlineIndex { get; init; }

        public string? Source { get; init; }

        public string? SourceLayer { get; init; }
    }

    private static void MergeOutlineLayer(
        JsonArray existingLayers,
        JsonArray convertedLayers,
        OutlineMergeContext context)
    {
        if (context.ExistingOutlineIndex >= 0 && context.ConvertedOutlineIndex >= 0)
        {
            if (existingLayers[context.ExistingOutlineIndex] is JsonObject existingOutline
                && convertedLayers[context.ConvertedOutlineIndex] is JsonObject convertedOutline)
            {
                MergePaint(existingOutline, convertedOutline, new LayerTypeTransition("line", "line"));
                MergeLayoutKeys(existingOutline, convertedOutline, []);
            }

            return;
        }

        if (context.ExistingOutlineIndex < 0 && context.ConvertedOutlineIndex >= 0
            && convertedLayers[context.ConvertedOutlineIndex]?.DeepClone() is JsonObject newOutline)
        {
            ApplySourceBinding(newOutline, context.Source, context.SourceLayer);
            existingLayers.Insert(context.PrimaryIndex + 1, newOutline);
            return;
        }

        if (context.ExistingOutlineIndex >= 0 && context.ConvertedOutlineIndex < 0)
        {
            existingLayers.RemoveAt(context.ExistingOutlineIndex);
        }
    }
}
