// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Rendering;

namespace Honua.Server.Features.Styling;

internal sealed partial class OgcStyleProjection
{
    public async Task<IReadOnlyList<OgcStyleSummary>> ListStylesAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);

        var summaries = new List<OgcStyleSummary>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        IReadOnlyList<StyleCatalogRecord> catalogStyles = [];
        if (_independentStyleCatalog is not null)
        {
            catalogStyles = await _independentStyleCatalog.ListStylesAsync(cancellationToken).ConfigureAwait(false);
            foreach (var style in catalogStyles.Where(style => !TryParseMirroredStyleId(style.StyleId, out _)))
            {
                seen.Add(style.StyleId);
                summaries.Add(new OgcStyleSummary(
                    style.StyleId,
                    string.IsNullOrWhiteSpace(style.Title) ? style.StyleId : style.Title!));
            }
        }

        // Phase 1: a storage-bound collection projects to one OGC style. A feature collection
        // always publishes one — its stored MapLibre style, or the layer default it renders with
        // until the first PUT — because OGC API Features advertises rel=stylesheet for it;
        // listing only stored styles left every advertised link on an unstyled collection 404.
        // Other resource types (rasters, tables) have no meaningful vector default and
        // project only when a MapLibre style is genuinely stored.
        var storedOnlyCandidates = new List<(string StyleId, MetadataV2Object Resource, int StorageLayerId)>();
        foreach (var resource in snapshot.Graph.Resources)
        {
            var styleId = LayerStyleIds.Of(resource);
            var storageLayerId = snapshot.ResolveStorageLayerId(resource);
            if (string.IsNullOrWhiteSpace(styleId) || !storageLayerId.HasValue || !seen.Add(styleId))
            {
                continue;
            }

            if (PublishesLayerDefault(resource))
            {
                summaries.Add(new OgcStyleSummary(styleId, ResolveTitle(resource)));
            }
            else
            {
                storedOnlyCandidates.Add((styleId, resource, storageLayerId.Value));
            }
        }

        // Read the canonical store directly so the in-memory default style synthesized for
        // unstyled layers does not appear. Fetch with bounded fan-out rather than one store
        // round trip per resource in sequence, so listing latency does not grow linearly with
        // catalog size. (A batch lookup on ILayerStyleCatalog would collapse this to one query.)
        const int lookupFanOut = 16;
        for (var offset = 0; offset < storedOnlyCandidates.Count; offset += lookupFanOut)
        {
            var batch = storedOnlyCandidates.GetRange(offset, Math.Min(lookupFanOut, storedOnlyCandidates.Count - offset));
            var stored = await Task.WhenAll(
                batch.Select(candidate => _styleCatalog.GetLayerStyleAsync(candidate.StorageLayerId, cancellationToken)))
                .ConfigureAwait(false);

            for (var i = 0; i < batch.Count; i++)
            {
                if (stored[i] is { } style && !string.IsNullOrWhiteSpace(style.MapLibreStyleJson))
                {
                    summaries.Add(new OgcStyleSummary(batch[i].StyleId, ResolveTitle(batch[i].Resource)));
                }
            }
        }

        // Phase 2: also surface standalone catalog styles that are not already
        // represented as a Phase 1 collection-keyed style.
        if (_independentStyleCatalog is not null)
        {
            foreach (var style in catalogStyles)
            {
                if (!seen.Add(style.StyleId))
                {
                    continue;
                }

                summaries.Add(new OgcStyleSummary(
                    style.StyleId,
                    string.IsNullOrWhiteSpace(style.Title) ? style.StyleId : style.Title!));
            }
        }

        summaries.Sort(static (a, b) => string.CompareOrdinal(a.StyleId, b.StyleId));
        return summaries;
    }

    public Task<OgcStylesheet?> GetStylesheetAsync(
        string styleId,
        OgcStyleEncoding encoding,
        CancellationToken cancellationToken = default)
        => ResolveStylesheetAsync(styleId, encoding, includeLayerDefault: false, cancellationToken);

    public Task<OgcStylesheet?> GetPublishedStylesheetAsync(
        string styleId,
        OgcStyleEncoding encoding,
        CancellationToken cancellationToken = default)
        => ResolveStylesheetAsync(styleId, encoding, includeLayerDefault: true, cancellationToken);

    private async Task<OgcStylesheet?> ResolveStylesheetAsync(
        string styleId,
        OgcStyleEncoding encoding,
        bool includeLayerDefault,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);

        var (resource, storageLayerId, _) = await ResolveStyledResourceAsync(styleId, cancellationToken).ConfigureAwait(false);
        if (resource is null || !storageLayerId.HasValue)
        {
            // Phase 2: the styleId may identify a standalone catalog style rather than a
            // Phase 1 collection-keyed style. Serve it from the independent catalog.
            return await GetCatalogStylesheetAsync(styleId, encoding, cancellationToken).ConfigureAwait(false);
        }

        var (layerStyleJson, storedVersion) = await ResolveLayerStyleJsonAsync(resource, storageLayerId.Value, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(layerStyleJson))
        {
            return Stamp(await ProjectLayerStylesheetAsync(
                resource, storageLayerId.Value, layerStyleJson, encoding, cancellationToken)
                .ConfigureAwait(false), storedVersion, layerStyleJson);
        }

        var catalogStylesheet = await GetCatalogStylesheetAsync(styleId, encoding, cancellationToken).ConfigureAwait(false);
        return catalogStylesheet is null && includeLayerDefault && PublishesLayerDefault(resource)
            ? ProjectLayerDefaultStylesheet(resource, storageLayerId.Value, encoding)
            : catalogStylesheet;
    }

    public async Task<OgcStylesheet?> GetAssociatedStylesheetAsync(
        string resourceId,
        string styleId,
        OgcStyleEncoding encoding,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);

        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.Index.ResourcesById.TryGetValue(resourceId, out var resource))
        {
            return null;
        }

        // Phase 1 styles are keyed by the collection's catalog id and live in the
        // per-layer store. Read that store directly so an unrelated standalone style
        // with the same global identifier can never shadow the collection style.
        if (string.Equals(LayerStyleIds.Of(resource), styleId, StringComparison.Ordinal))
        {
            var storageLayerId = snapshot.ResolveStorageLayerId(resource);
            if (!storageLayerId.HasValue)
            {
                return null;
            }

            var (layerStyleJson, storedVersion) = await ResolveLayerStyleJsonAsync(resource, storageLayerId.Value, cancellationToken).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(layerStyleJson)
                ? null
                : Stamp(await ProjectLayerStylesheetAsync(
                    resource, storageLayerId.Value, layerStyleJson, encoding, cancellationToken)
                    .ConfigureAwait(false), storedVersion, layerStyleJson);
        }

        var isAssociatedCatalogStyle = resource.StyleResourceIds.Any(styleResourceId =>
            snapshot.Index.ResourcesById.TryGetValue(styleResourceId, out var styleResource) &&
            styleResource.Type == MetadataV2ObjectType.Style &&
            string.Equals(styleResource.Metadata.Name, styleId, StringComparison.Ordinal));

        return isAssociatedCatalogStyle
            ? await GetCatalogStylesheetAsync(styleId, encoding, cancellationToken).ConfigureAwait(false)
            : null;
    }

    // A layer's saved presentation (the Console drawingInfo override) is what its server-rendered
    // outputs draw, so the vector style documents serve it too, ahead of the stored MapLibre style.
    private JsonElement? SavedPresentation(MetadataV2Object resource, int storageLayerId)
        => RasterMapRenderingPipeline.ResolveSavedDrawingInfoMapLibreStyle(resource, storageLayerId, _geoServicesConverter) is not null
            && RasterMapRenderingPipeline.TryGetSavedDrawingInfo(resource, out var saved)
                ? saved
                : null;

    // The served document is the saved presentation when one exists, else the stored style; the stored
    // version is returned either way so the shared-style ETag changes when either one changes.
    private async Task<(string? Json, int StoredVersion)> ResolveLayerStyleJsonAsync(
        MetadataV2Object resource, int storageLayerId, CancellationToken cancellationToken)
    {
        var stored = await _styleCatalog.GetLayerStyleAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
        var saved = RasterMapRenderingPipeline.ResolveSavedDrawingInfoMapLibreStyle(resource, storageLayerId, _geoServicesConverter);
        return (saved ?? stored?.MapLibreStyleJson, stored?.StyleVersion ?? 0);
    }

    private async Task<OgcStylesheet?> ProjectLayerStylesheetAsync(
        MetadataV2Object resource,
        int storageLayerId,
        string mapLibreJson,
        OgcStyleEncoding encoding,
        CancellationToken cancellationToken)
    {
        if (encoding == OgcStyleEncoding.GlStyle)
        {
            return new OgcStylesheet(mapLibreJson, OgcStyleMediaTypes.GlStyle, OgcStyleEncoding.GlStyle);
        }

        if (encoding == OgcStyleEncoding.GeoServicesDrawingInfo)
        {
            // GSR renderer is a server-side projection of the canonical MapLibre style (ADR-0002): the style
            // service back-generates drawingInfo from the stored MapLibre. A saved presentation is served as
            // saved, as the MapLibre and SLD encodings above derive from it.
            var drawingInfo = SavedPresentation(resource, storageLayerId) ?? await _styleService
                .GetDrawingInfoAsync(resource, storageLayerId, cancellationToken)
                .ConfigureAwait(false);
            if (drawingInfo is not { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) })
            {
                return null;
            }

            return new OgcStylesheet(
                drawingInfo.Value.GetRawText(),
                OgcStyleMediaTypes.GeoServicesDrawingInfo,
                OgcStyleEncoding.GeoServicesDrawingInfo);
        }

        var sld = DeriveSld(mapLibreJson, resource, storageLayerId, encoding);
        return sld;
    }

    internal static bool PublishesLayerDefault(MetadataV2Object resource)
        => resource.Type == MetadataV2ObjectType.FeatureDataset;

    // The default a feature collection renders with before its first PUT, built exactly
    // as LayerStyleService builds it for the per-layer style routes. Computed in memory only:
    // persisting it would stamp a style revision on a read path.
    private static OgcStylesheet ProjectLayerDefaultStylesheet(
        MetadataV2Object resource,
        int storageLayerId,
        OgcStyleEncoding encoding)
    {
        var layer = StyleLayerDescriptor.FromResource(resource, storageLayerId);
        var mapLibreJson = StyleJsonUtilities.Serialize(StyleDefaults.BuildDefaultMapLibreStyle(layer));
        OgcStylesheet sheet = encoding switch
        {
            OgcStyleEncoding.GlStyle => new OgcStylesheet(
                mapLibreJson,
                OgcStyleMediaTypes.GlStyle,
                OgcStyleEncoding.GlStyle),
            OgcStyleEncoding.GeoServicesDrawingInfo => new OgcStylesheet(
                MapLibreToGeoServicesConverter.Convert(mapLibreJson, layer),
                OgcStyleMediaTypes.GeoServicesDrawingInfo,
                OgcStyleEncoding.GeoServicesDrawingInfo),
            _ => DeriveSld(mapLibreJson, resource, storageLayerId, encoding),
        };
        return sheet with { StoredVersion = 0, CanonicalMapLibreJson = mapLibreJson };
    }
}
