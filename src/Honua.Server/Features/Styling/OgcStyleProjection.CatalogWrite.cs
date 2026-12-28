// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Styling;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Rendering;

namespace Honua.Server.Features.Styling;

internal sealed partial class OgcStyleProjection
{
    // Replaces the canonical MapLibre document of an existing catalog style, keeping its
    // descriptive metadata and letting the store increment style_version. The cached
    // drawingInfo column is rewritten in the same statement from the document being
    // stored, so it can never outlive the canonical style it mirrors. Reads still derive
    // the GSR encoding from the canonical style rather than trusting that cache.
    // Returns the layers associated with the style, or null when the store has no such style.
    private async Task<IReadOnlyList<int>?> PersistCatalogStyleAsync(
        CatalogStyleDocument document,
        CancellationToken cancellationToken)
    {
        var (existing, mapLibreStyleJson) = (document.Existing, document.MapLibreStyleJson);
        var descriptor = StandaloneStyleDescriptor.FromMapLibre(existing.StyleId, mapLibreStyleJson);
        var drawingInfoJson = MapLibreToGeoServicesConverter.Convert(mapLibreStyleJson, descriptor);
        var updated = document.ExpectedVersion is { } expected
            ? await _independentStyleCatalog!
                .UpdateStyleIfVersionAsync(
                    existing.StyleId,
                    new ConditionalStyleWrite { MapLibreStyleJson = mapLibreStyleJson, DrawingInfoJson = drawingInfoJson, ExpectedVersion = expected },
                    cancellationToken)
                .ConfigureAwait(false)
            : await _independentStyleCatalog!
                .UpdateStyleAsync(
                    existing.StyleId,
                    mapLibreStyleJson,
                    existing.Title,
                    existing.Description,
                    drawingInfoJson,
                    revisedBy: null,
                    changeSummary: null,
                    cancellationToken)
                .ConfigureAwait(false);
        if (updated is null)
        {
            return null;
        }

        var associatedLayerIds = await ListAssociatedLayerIdsAsync(existing.StyleId).ConfigureAwait(false);
        if (_styleGraphSync is not null)
        {
            // The catalog write above has already committed and incremented style_version, so
            // this mirror into the metadata-v2 graph is strictly post-commit. Reporting a
            // failure here would surface a successful edit as a 500: the endpoint would skip
            // its output-cache eviction (serving the stale list for the whole TTL) and a
            // client retry would apply a second revision of an edit that already landed.
            // Best-effort, mirroring LayerStyleService's own catalog/graph sync — log it and
            // let StyleResourceIds lag until the next publish. Request cancellation can no
            // longer abort this path: the write is already durable, and the endpoint still
            // has to observe Updated so it can evict its output cache.
            var postCommitToken = CancellationToken.None;
            foreach (var layerId in associatedLayerIds)
            {
                try
                {
                    await _styleGraphSync.SyncLayerStylesAsync(layerId, postCommitToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Each layer is an independent public projection. A conflict on one
                    // must not leave every later association stale.
                    LayerStyleLog.StandaloneStyleGraphSyncFailed(_logger, existing.StyleId, ex);
                }
            }
        }

        return associatedLayerIds;
    }

    // Post-commit and best-effort: a failed listing must not report a committed edit as failed.
    private async Task<IReadOnlyList<int>> ListAssociatedLayerIdsAsync(string styleId)
    {
        try
        {
            var associations = await _independentStyleCatalog!
                .ListAssociationsAsync(CancellationToken.None)
                .ConfigureAwait(false);
            return associations
                .Where(association => string.Equals(association.StyleId, styleId, StringComparison.Ordinal))
                .Select(association => association.LayerId)
                .Distinct()
                .ToArray();
        }
        // Intentional broad catch: a post-commit failure, including cancellation raised by a dependency.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LayerStyleLog.StandaloneStyleGraphSyncFailed(_logger, styleId, ex);
            return [];
        }
    }

    private static bool TryValidateDrawingInfoShape(JsonElement drawingInfo, out string error)
    {
        if (drawingInfo.ValueKind != JsonValueKind.Object)
        {
            error = "drawingInfo must be a JSON object.";
            return false;
        }

        if (!drawingInfo.TryGetProperty("renderer", out var renderer)
            || renderer.ValueKind != JsonValueKind.Object)
        {
            error = "drawingInfo.renderer must be a JSON object.";
            return false;
        }

        if (!renderer.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(type.GetString()))
        {
            error = "drawingInfo.renderer.type must be a non-empty string.";
            return false;
        }

        foreach (var propertyName in new[] { "uniqueValueInfos", "classBreakInfos" })
        {
            if (!renderer.TryGetProperty(propertyName, out var infos)
                || infos.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            if (infos.EnumerateArray().Any(info => info.ValueKind != JsonValueKind.Object))
            {
                error = $"drawingInfo.renderer.{propertyName} entries must be JSON objects.";
                return false;
            }
        }

        error = string.Empty;
        return true;
    }

    public async Task<OgcStyleCreateResult> CreateStyleAsync(
        string? styleId,
        string mapLibreStyleJson,
        bool strict,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mapLibreStyleJson);

        if (_independentStyleCatalog is null)
        {
            return new OgcStyleCreateResult(
                OgcStyleCreateStatus.Invalid,
                null,
                "Standalone style creation requires the independent style catalog, which is not configured.");
        }

        if (!TryValidateStandaloneMapLibre(mapLibreStyleJson, strict, out var error))
        {
            return new OgcStyleCreateResult(OgcStyleCreateStatus.Invalid, null, error);
        }

        var resolvedStyleId = string.IsNullOrWhiteSpace(styleId)
            ? $"style-{Guid.NewGuid():N}"
            : styleId.Trim();

        if (TryParseMirroredStyleId(resolvedStyleId, out var reservedLayerId))
        {
            return new OgcStyleCreateResult(
                OgcStyleCreateStatus.Conflict,
                null,
                $"Style identifier '{resolvedStyleId}' is reserved for layer {reservedLayerId}'s canonical mirror.");
        }

        var (collidingResource, _, _) = await ResolveResourceAsync(resolvedStyleId, cancellationToken).ConfigureAwait(false);
        if (collidingResource is not null)
        {
            return new OgcStyleCreateResult(
                OgcStyleCreateStatus.Conflict,
                null,
                $"Style identifier '{resolvedStyleId}' is already owned by a collection.");
        }

        var created = await _independentStyleCatalog
            .CreateStyleAsync(resolvedStyleId, mapLibreStyleJson, title: resolvedStyleId, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (created is null)
        {
            return new OgcStyleCreateResult(
                OgcStyleCreateStatus.Conflict,
                null,
                $"A style with identifier '{resolvedStyleId}' already exists.");
        }

        return new OgcStyleCreateResult(OgcStyleCreateStatus.Created, created.StyleId, null);
    }

    public async Task<OgcStyleDeleteResult> DeleteStyleAsync(
        string styleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);

        if (_independentStyleCatalog is null)
        {
            return new OgcStyleDeleteResult(
                OgcStyleDeleteStatus.NotFound,
                "Standalone style deletion requires the independent style catalog, which is not configured.");
        }

        int? protectedLayerId = null;
        if (TryParseMirroredStyleId(styleId, out var mirroredLayerId))
        {
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot.Index.ResourcesByStorageLayerId.ContainsKey(mirroredLayerId))
            {
                protectedLayerId = mirroredLayerId;
            }
        }

        var deleteResult = await _independentStyleCatalog
            .DeleteStyleAsync(styleId, protectedLayerId, cancellationToken)
            .ConfigureAwait(false);
        if (deleteResult.Status == StyleCatalogDeleteStatus.Protected)
        {
            return new OgcStyleDeleteResult(
                OgcStyleDeleteStatus.Forbidden,
                $"Style '{styleId}' is a layer's mirrored default style and cannot be deleted through this surface.");
        }

        if (deleteResult.Status == StyleCatalogDeleteStatus.NotFound)
        {
            return new OgcStyleDeleteResult(OgcStyleDeleteStatus.NotFound, $"Style '{styleId}' not found.");
        }

        if (_styleGraphSync is not null)
        {
            // The catalog delete has committed and cascaded its associations. Reconcile the
            // layers captured before that cascade so their StyleResourceIds do not expose
            // the deleted record. As with updates, this post-commit mirror is best-effort and
            // detached from request cancellation so the endpoint can evict its output cache.
            var postCommitToken = CancellationToken.None;
            foreach (var layerId in deleteResult.AssociatedLayerIds)
            {
                try
                {
                    await _styleGraphSync.SyncLayerStylesAsync(layerId, postCommitToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LayerStyleLog.StandaloneStyleGraphSyncFailed(_logger, styleId, ex);
                }
            }
        }

        return new OgcStyleDeleteResult(OgcStyleDeleteStatus.Deleted, null)
        {
            AssociatedLayerIds = deleteResult.AssociatedLayerIds,
        };
    }
}
