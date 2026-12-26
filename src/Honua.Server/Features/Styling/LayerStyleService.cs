// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Admin;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Styling;

internal sealed class LayerStyleService : ILayerStyleService
{
    private const string SavedPresentationChangedMessage =
        "The layer's saved drawing settings changed while the style was being saved. Reload the layer and try again.";

    private readonly ILayerStyleCatalog _styleCatalog;
    private readonly ILogger<LayerStyleService> _logger;
    private readonly IMetadataV2GraphProvider? _metadataV2GraphProvider;
    private readonly IStyleCatalog? _independentStyleCatalog;
    private readonly IMetadataV2StyleGraphSync? _styleGraphSync;
    private readonly IMetadataV2GraphStore? _graphStore;

    public LayerStyleService(
        ILayerStyleCatalog styleCatalog,
        ILogger<LayerStyleService> logger,
        IMetadataV2GraphProvider? metadataV2GraphProvider = null,
        IStyleCatalog? independentStyleCatalog = null,
        IMetadataV2StyleGraphSync? styleGraphSync = null,
        IMetadataV2GraphStore? graphStore = null)
    {
        _styleCatalog = styleCatalog ?? throw new ArgumentNullException(nameof(styleCatalog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _metadataV2GraphProvider = metadataV2GraphProvider;
        _independentStyleCatalog = independentStyleCatalog;
        _styleGraphSync = styleGraphSync;
        _graphStore = graphStore;
    }

    public async Task<LayerStyleSnapshot?> GetStyleAsync(
        MetadataV2Object resource,
        int layerId,
        CancellationToken cancellationToken = default)
    {
        var styleLayer = await ResolveStyleLayerAsync(resource, layerId, cancellationToken).ConfigureAwait(false);
        var stored = await _styleCatalog.GetLayerStyleAsync(styleLayer.Id, cancellationToken).ConfigureAwait(false);
        if (stored == null)
        {
            return null;
        }

        var mapLibreJson = stored.MapLibreStyleJson;
        var hasStoredMapLibre = !string.IsNullOrWhiteSpace(mapLibreJson);
        if (!hasStoredMapLibre)
        {
            // Lazy default for newly-published layers that have not yet
            // received a PUT.  Computed in memory only — persisting it would
            // increment style_version and stamp style_revised_at on a read
            // path, contradicting the PUT-only revision contract documented
            // in docs/gis/style-engine-protocol-consumption.md.  The first
            // PUT lands the genuine revision metadata.
            var defaultStyle = StyleDefaults.BuildDefaultMapLibreStyle(styleLayer);
            mapLibreJson = StyleJsonUtilities.Serialize(defaultStyle);
        }

        var drawingInfoJson = stored.DrawingInfoJson;
        if (string.IsNullOrWhiteSpace(drawingInfoJson))
        {
            drawingInfoJson = MapLibreToGeoServicesConverter.Convert(mapLibreJson!, styleLayer);
            if (hasStoredMapLibre)
            {
                // Cache the back-generated drawingInfo only when we have a
                // canonical MapLibre row to mirror.  SetDrawingInfoAsync does
                // not touch revision metadata, so this preserves the PUT-only
                // contract.  For unstyled layers the drawingInfo column stays
                // NULL until the first PUT lands a canonical row.
                _ = await _styleCatalog.SetDrawingInfoAsync(styleLayer.Id, drawingInfoJson, cancellationToken).ConfigureAwait(false);
            }
        }

        return BuildSnapshot(stored, mapLibreJson!, drawingInfoJson);
    }

    public async Task<JsonElement?> GetDrawingInfoAsync(
        MetadataV2Object resource,
        int layerId,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await GetStyleAsync(resource, layerId, cancellationToken).ConfigureAwait(false);
        return snapshot?.DrawingInfo;
    }

    public async Task<LayerStyleUpdateResult> UpdateStyleAsync(
        MetadataV2Object resource,
        int layerId,
        JsonElement? mapLibreStyle,
        JsonElement? drawingInfo,
        string? revisedBy = null,
        string? changeSummary = null,
        CancellationToken cancellationToken = default)
    {
        var styleLayer = await ResolveStyleLayerAsync(resource, layerId, cancellationToken).ConfigureAwait(false);
        var hasMapLibre = mapLibreStyle.HasValue && mapLibreStyle.Value.ValueKind != JsonValueKind.Null;
        var hasDrawingInfo = drawingInfo.HasValue && drawingInfo.Value.ValueKind != JsonValueKind.Null;

        if (!hasMapLibre && !hasDrawingInfo)
        {
            return new LayerStyleUpdateResult(
                LayerStyleUpdateStatus.Invalid,
                null,
                "Either mapLibreStyle or drawingInfo must be provided.");
        }

        if (hasMapLibre)
        {
            var request = new MapLibreStyleStore
            {
                Resource = resource,
                StyleLayer = styleLayer,
                MapLibreStyle = mapLibreStyle!.Value,
                RevisedBy = revisedBy,
                ChangeSummary = changeSummary
            };
            return await StoreMapLibreStyleAsync(
                request,
                (layer, normalized) => _styleCatalog.SetMapLibreStyleAsync(layer, normalized, revisedBy, changeSummary, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        if (LayerRendererValidation.FindProblem(drawingInfo!.Value, resource) is { } rendererProblem)
        {
            return new LayerStyleUpdateResult(LayerStyleUpdateStatus.Invalid, null, rendererProblem);
        }

        return await SaveMergedDrawingInfoAsync(
            new DrawingInfoMergeSave
            {
                Resource = resource,
                StyleLayer = styleLayer,
                DrawingInfo = drawingInfo.Value,
                RevisedBy = revisedBy,
                ChangeSummary = changeSummary,
            },
            cancellationToken).ConfigureAwait(false);
    }

    private sealed record DrawingInfoMergeSave
    {
        public required MetadataV2Object Resource { get; init; }

        public required StyleLayerDescriptor StyleLayer { get; init; }

        public required JsonElement DrawingInfo { get; init; }

        public string? RevisedBy { get; init; }

        public string? ChangeSummary { get; init; }
    }

    private async Task<LayerStyleUpdateResult> SaveMergedDrawingInfoAsync(
        DrawingInfoMergeSave request,
        CancellationToken cancellationToken)
    {
        var conversion = GeoServicesToMapLibreConverter.Convert(request.DrawingInfo, request.StyleLayer);
        var existing = await _styleCatalog.GetLayerStyleAsync(request.StyleLayer.Id, cancellationToken).ConfigureAwait(false);
        var merged = DrawingInfoStyleMerger.Merge(new DrawingInfoStyleMergeRequest
        {
            ExistingMapLibreStyleJson = existing?.MapLibreStyleJson,
            ConvertedMapLibreStyleJson = conversion.MapLibreStyleJson,
            DrawingInfo = request.DrawingInfo,
            Layer = request.StyleLayer,
        });
        IReadOnlyList<UnsupportedSymbolizerInfo> unsupported = merged.Warnings.Count == 0
            ? conversion.Unsupported
            : [.. conversion.Unsupported, .. merged.Warnings];
        var preMerged = new PreMergedStyleStore
        {
            Resource = request.Resource,
            StyleLayer = request.StyleLayer,
            MapLibreJson = merged.MapLibreStyleJson,
            DrawingInfoJson = request.DrawingInfo.GetRawText(),
            RevisedBy = request.RevisedBy,
            ChangeSummary = request.ChangeSummary,
        };
        var result = await PersistPreMergedStyleAsync(
            preMerged,
            (layer, json, info) => _styleCatalog.SetStyleAsync(layer, json, info, request.RevisedBy, request.ChangeSummary, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return result.Status == LayerStyleUpdateStatus.Updated
            ? result with { UnsupportedSymbolizers = unsupported }
            : result;
    }

    public async Task<LayerStyleUpdateResult> UpdateMapLibreStyleIfVersionAsync(
        MetadataV2Object resource,
        ConditionalLayerStyle update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var request = new MapLibreStyleStore
        {
            Resource = resource,
            StyleLayer = await ResolveStyleLayerAsync(resource, update.LayerId, cancellationToken).ConfigureAwait(false),
            MapLibreStyle = update.MapLibreStyle
        };
        var result = await StoreMapLibreStyleAsync(
            request,
            (layer, normalized) => _styleCatalog.SetStyleIfVersionAsync(
                layer,
                new ConditionalStyleWrite { MapLibreStyleJson = normalized, ExpectedVersion = update.ExpectedVersion },
                cancellationToken),
            cancellationToken).ConfigureAwait(false);

        // The precondition was checked against a version that has since moved on; nothing was stored.
        return result.Status == LayerStyleUpdateStatus.NotFound
            ? new LayerStyleUpdateResult(LayerStyleUpdateStatus.PreconditionFailed, null, null)
            : result;
    }

    public async Task<LayerStyleUpdateResult> SaveMergedDrawingInfoStyleAsync(
        MetadataV2Object resource,
        MergedDrawingInfoStyleWrite write,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var styleLayer = await ResolveStyleLayerAsync(resource, write.LayerId, cancellationToken).ConfigureAwait(false);
        var preMerged = new PreMergedStyleStore
        {
            Resource = resource,
            StyleLayer = styleLayer,
            MapLibreJson = write.MapLibreStyleJson,
            DrawingInfoJson = write.DrawingInfoJson,
        };

        if (write.ExpectedVersion is { } expected)
        {
            var conditional = await PersistPreMergedStyleAsync(
                preMerged,
                (layer, json, info) => _styleCatalog.SetStyleIfVersionAsync(
                    layer,
                    new ConditionalStyleWrite { MapLibreStyleJson = json, DrawingInfoJson = info, ExpectedVersion = expected },
                    cancellationToken),
                cancellationToken).ConfigureAwait(false);
            return conditional.Status == LayerStyleUpdateStatus.NotFound
                ? new LayerStyleUpdateResult(LayerStyleUpdateStatus.PreconditionFailed, null, null)
                : conditional;
        }

        return await PersistPreMergedStyleAsync(
            preMerged,
            (layer, json, info) => _styleCatalog.SetStyleAsync(layer, json, info, revisedBy: null, changeSummary: null, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<LayerStyleUpdateResult> PersistPreMergedStyleAsync(
        PreMergedStyleStore request,
        Func<int, string, string, Task<LayerStyleDefinition?>> store,
        CancellationToken cancellationToken)
    {
        if (await SavedPresentationChangedAsync(request.Resource, request.StyleLayer.Id, cancellationToken).ConfigureAwait(false))
        {
            return new LayerStyleUpdateResult(
                LayerStyleUpdateStatus.PreconditionFailed,
                null,
                SavedPresentationChangedMessage);
        }

        var updated = await store(request.StyleLayer.Id, request.MapLibreJson, request.DrawingInfoJson).ConfigureAwait(false);
        if (updated == null)
        {
            return new LayerStyleUpdateResult(LayerStyleUpdateStatus.NotFound, null, null);
        }

        var generated = MapLibreToGeoServicesConverter.ConvertWithDowngrades(request.MapLibreJson, request.StyleLayer);
        await RetireSavedPresentationAsync(request.Resource, request.StyleLayer.Id).ConfigureAwait(false);
        await SyncIndependentStyleCatalogAsync(
            request.StyleLayer.Id,
            request.Resource,
            request.MapLibreJson,
            request.DrawingInfoJson,
            request.RevisedBy,
            request.ChangeSummary,
            cancellationToken).ConfigureAwait(false);

        return new LayerStyleUpdateResult(
            LayerStyleUpdateStatus.Updated,
            BuildSnapshot(await ReadSavedStyleAsync(updated, cancellationToken).ConfigureAwait(false), request.MapLibreJson, request.DrawingInfoJson),
            null,
            generated.Downgrades);
    }

    private sealed record PreMergedStyleStore
    {
        public required MetadataV2Object Resource { get; init; }

        public required StyleLayerDescriptor StyleLayer { get; init; }

        public required string MapLibreJson { get; init; }

        public required string DrawingInfoJson { get; init; }

        public string? RevisedBy { get; init; }

        public string? ChangeSummary { get; init; }
    }

    private async Task<LayerStyleUpdateResult> StoreMapLibreStyleAsync(
        MapLibreStyleStore request,
        Func<int, string, Task<LayerStyleDefinition?>> store,
        CancellationToken cancellationToken)
    {
        var (resource, styleLayer) = (request.Resource, request.StyleLayer);
        if (!MapLibreStyleNormalizer.TryNormalize(request.MapLibreStyle, styleLayer, out var normalized, out var error))
        {
            return new LayerStyleUpdateResult(LayerStyleUpdateStatus.Invalid, null, error);
        }

        if (await SavedPresentationChangedAsync(resource, styleLayer.Id, cancellationToken).ConfigureAwait(false))
        {
            return new LayerStyleUpdateResult(
                LayerStyleUpdateStatus.PreconditionFailed,
                null,
                SavedPresentationChangedMessage);
        }

        var updated = await store(styleLayer.Id, normalized).ConfigureAwait(false);
        if (updated == null)
        {
            return new LayerStyleUpdateResult(LayerStyleUpdateStatus.NotFound, null, null);
        }

        var generatedDrawingInfo = await RetireAndSyncMapLibreStyleAsync(request, normalized, cancellationToken)
            .ConfigureAwait(false);

        return new LayerStyleUpdateResult(
            LayerStyleUpdateStatus.Updated,
            BuildSnapshot(await ReadSavedStyleAsync(updated, cancellationToken).ConfigureAwait(false), normalized, generatedDrawingInfo.DrawingInfoJson),
            null,
            generatedDrawingInfo.Downgrades);
    }

    private async Task<DrawingInfoConversion> RetireAndSyncMapLibreStyleAsync(
        MapLibreStyleStore request,
        string normalized,
        CancellationToken cancellationToken)
    {
        var generatedDrawingInfo = MapLibreToGeoServicesConverter.ConvertWithDowngrades(normalized, request.StyleLayer);
        await RetireSavedPresentationAsync(request.Resource, request.StyleLayer.Id).ConfigureAwait(false);
        await SyncIndependentStyleCatalogAsync(
            request.StyleLayer.Id,
            request.Resource,
            normalized,
            generatedDrawingInfo.DrawingInfoJson,
            request.RevisedBy,
            request.ChangeSummary,
            cancellationToken).ConfigureAwait(false);
        return generatedDrawingInfo;
    }

    private sealed record MapLibreStyleStore
    {
        public required MetadataV2Object Resource { get; init; }

        public required StyleLayerDescriptor StyleLayer { get; init; }

        public required JsonElement MapLibreStyle { get; init; }

        public string? RevisedBy { get; init; }

        public string? ChangeSummary { get; init; }
    }

    // Every renderer and style document prefers a layer's saved presentation (the Console drawingInfo
    // override) to its stored style, so a newer style write retires the override; otherwise the
    // style just written would never show. Only remove it when it still matches what the caller saw.
    private async Task<bool> SavedPresentationChangedAsync(
        MetadataV2Object expectedResource,
        int storageLayerId,
        CancellationToken cancellationToken)
    {
        if (_graphStore is null)
        {
            return false;
        }

        var current = await _graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var target = AdminLayerConfigurationTargets.Resolve(current, storageLayerId);
        return !target.IsAmbiguous
            && target.Resource is not null
            && !SavedPresentationMatches(expectedResource, target.Resource);
    }

    private static bool SavedPresentationMatches(MetadataV2Object expected, MetadataV2Object current)
    {
        var hadExpected = RasterMapRenderingPipeline.TryGetSavedDrawingInfo(expected, out var expectedDrawingInfo);
        var hasCurrent = RasterMapRenderingPipeline.TryGetSavedDrawingInfo(current, out var currentDrawingInfo);
        return hadExpected == hasCurrent
            && (!hadExpected || JsonElement.DeepEquals(expectedDrawingInfo, currentDrawingInfo));
    }

    private async Task RetireSavedPresentationAsync(MetadataV2Object resource, int storageLayerId)
    {
        if (_graphStore is null || !RasterMapRenderingPipeline.TryGetSavedDrawingInfo(resource, out _))
        {
            return;
        }

        // The style write has committed; a cancelled request must not leave the old override in front of it,
        // while drawing settings saved after the caller read the layer must never be removed.
        var target = await AdminLayerConfigurationTargets.WriteAsync(
                _graphStore,
                storageLayerId,
                current => SavedPresentationMatches(resource, current) ? WithoutSavedPresentation(current) : current,
                CancellationToken.None)
            .ConfigureAwait(false);
        if (target.IsAmbiguous || target.Resource is null)
        {
            LayerStyleLog.SavedPresentationNotRetired(_logger, storageLayerId);
        }
    }

    private static MetadataV2Object WithoutSavedPresentation(MetadataV2Object resource)
        => resource with
        {
            Extensions = resource.Extensions
                .Where(pair => !RasterMapRenderingPipeline.IsSavedDrawingInfoKey(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
        };

    private async Task SyncIndependentStyleCatalogAsync(
        int storageLayerId,
        MetadataV2Object resource,
        string mapLibreStyleJson,
        string? drawingInfoJson,
        string? revisedBy,
        string? changeSummary,
        CancellationToken cancellationToken)
    {
        if (_independentStyleCatalog is null)
        {
            return;
        }

        var styleId = $"style-layer-{storageLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        var title = resource.Metadata.Title ?? resource.Metadata.Name;

        _ = await _independentStyleCatalog
            .UpsertStyleAsync(
                styleId,
                mapLibreStyleJson,
                title,
                resource.Metadata.Description,
                drawingInfoJson,
                revisedBy,
                changeSummary,
                cancellationToken)
            .ConfigureAwait(false);

        _ = await _independentStyleCatalog
            .AssociateLayerAsync(storageLayerId, styleId, ordinal: 0, cancellationToken)
            .ConfigureAwait(false);

        if (_styleGraphSync is not null)
        {
            try
            {
                await _styleGraphSync.SyncLayerStylesAsync(storageLayerId, CancellationToken.None).ConfigureAwait(false);
            }
            // The authoritative catalog writes have committed; a failed graph mirror must
            // not report the applied edit as a failure and encourage a duplicate revision.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LayerStyleLog.StandaloneStyleGraphSyncFailed(_logger, styleId, ex);
            }
        }
    }

    private async Task<LayerStyleDefinition> ReadSavedStyleAsync(LayerStyleDefinition fallback, CancellationToken cancellationToken)
    {
        if (_independentStyleCatalog is null)
            return fallback;
        return await _styleCatalog.GetLayerStyleAsync(fallback.LayerId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The saved layer style could not be read.");
    }

    private async ValueTask<StyleLayerDescriptor> ResolveStyleLayerAsync(
        MetadataV2Object resource,
        int layerId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var storageLayerId = layerId;
        if (_metadataV2GraphProvider is not null)
        {
            var snapshot = await _metadataV2GraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            storageLayerId = snapshot.Index.StorageBindingsByStorageLayerId.TryGetValue(layerId, out var binding) &&
                string.Equals(binding.ResourceId, resource.Metadata.Id, StringComparison.Ordinal)
                ? layerId
                : snapshot.ResolveStorageLayerId(resource) ?? layerId;
        }

        return StyleLayerDescriptor.FromResource(resource, storageLayerId);
    }

    private static LayerStyleSnapshot BuildSnapshot(LayerStyleDefinition stored, string mapLibreJson, string drawingInfoJson)
    {
        return new LayerStyleSnapshot(
            StyleJsonUtilities.ParseJsonElement(StyleGlyphs.EnsureReferenced(mapLibreJson)),
            StyleJsonUtilities.ParseJsonElement(drawingInfoJson),
            stored.StyleVersion,
            stored.StyleRevisedAt,
            stored.StyleRevisedBy,
            stored.StyleChangeSummary);
    }
}
