// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Rendering;

namespace Honua.Server.Features.Styling;

internal sealed partial class OgcStyleProjection
{
    public async Task<OgcStyleUpdateResult> UpdateStyleAsync(
        string styleId,
        string mapLibreStyleJson,
        OgcStyleWriteOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);
        ArgumentNullException.ThrowIfNull(mapLibreStyleJson);
        ArgumentNullException.ThrowIfNull(options);

        var (resource, storageLayerId, _) = await ResolveStyledResourceAsync(styleId, cancellationToken).ConfigureAwait(false);
        if (resource is null || !storageLayerId.HasValue)
        {
            // Phase 2: the styleId may identify a catalog style rather than a collection-keyed
            // one. Keep PUT symmetric with POST/DELETE, which already reach the catalog.
            var bound = await ResolveMirroredLayerStyleAsync(styleId, cancellationToken).ConfigureAwait(false);
            if (bound is null)
            {
                return await UpdateCatalogStyleAsync(styleId, mapLibreStyleJson, options, cancellationToken).ConfigureAwait(false);
            }

            (resource, storageLayerId) = (bound.Value.Resource, bound.Value.StorageLayerId);
        }

        var result = await WriteLayerMapLibreAsync(
                resource, new OgcLayerStyleWrite(storageLayerId.Value, mapLibreStyleJson, options), cancellationToken)
            .ConfigureAwait(false);
        return result.Status == OgcStyleUpdateStatus.NotFound
            ? result with { ErrorMessage = $"Style '{styleId}' not found." }
            : result;
    }

    public async Task<OgcStyleUpdateResult> UpdateStyleFromDrawingInfoAsync(
        string styleId,
        string drawingInfoJson,
        OgcStyleWriteOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);
        ArgumentNullException.ThrowIfNull(drawingInfoJson);
        ArgumentNullException.ThrowIfNull(options);

        JsonElement drawingInfo;
        try
        {
            using var document = JsonDocument.Parse(drawingInfoJson);
            drawingInfo = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return new OgcStyleUpdateResult(OgcStyleUpdateStatus.Invalid, "drawingInfo is not valid JSON.");
        }

        if (!TryValidateDrawingInfoShape(drawingInfo, out var shapeError))
        {
            return new OgcStyleUpdateResult(
                OgcStyleUpdateStatus.Invalid,
                shapeError);
        }

        var (resource, storageLayerId, _) = await ResolveStyledResourceAsync(styleId, cancellationToken).ConfigureAwait(false);
        if (resource is null || !storageLayerId.HasValue)
        {
            // Phase 2: catalog styles accept the negotiated GSR encoding on write too, so
            // the console's drawingInfo authoring mode reaches them.
            var bound = await ResolveMirroredLayerStyleAsync(styleId, cancellationToken).ConfigureAwait(false);
            if (bound is null)
            {
                return await UpdateCatalogStyleFromDrawingInfoAsync(styleId, drawingInfo, options, cancellationToken).ConfigureAwait(false);
            }

            (resource, storageLayerId) = (bound.Value.Resource, bound.Value.StorageLayerId);
        }

        if (LayerRendererValidation.FindProblem(drawingInfo, resource) is { } rendererProblem)
        {
            return new OgcStyleUpdateResult(OgcStyleUpdateStatus.Invalid, rendererProblem);
        }

        // Convert GSR drawingInfo -> canonical MapLibre server-side (ADR-0002), capturing lossy symbolizers.
        var geometryType = resource.Spatial?.GeometryType ?? MetadataV2GeometryType.None;
        var styleName = string.IsNullOrWhiteSpace(resource.Metadata.Name) ? styleId : resource.Metadata.Name;
        var conversion = _geoServicesConverter.Convert(drawingInfo, storageLayerId.Value, styleName, geometryType);
        var existing = await _styleCatalog.GetLayerStyleAsync(storageLayerId.Value, cancellationToken).ConfigureAwait(false);
        var merged = DrawingInfoStyleMerger.Merge(new DrawingInfoStyleMergeRequest
        {
            ExistingMapLibreStyleJson = existing?.MapLibreStyleJson,
            ConvertedMapLibreStyleJson = conversion.MapLibreStyleJson,
            DrawingInfo = drawingInfo,
            Layer = new StyleLayerDescriptor(storageLayerId.Value, styleName, geometryType),
        });

        var warnings = FormatUnsupportedWarnings(conversion.Unsupported, merged.Warnings);

        // Strict: never persist a lossy conversion — reject so the operator can adjust the renderer.
        if (options.Strict && warnings is { Length: > 0 })
        {
            return new OgcStyleUpdateResult(
                OgcStyleUpdateStatus.Invalid,
                "The renderer uses features the canonical MapLibre style cannot represent. Resubmit without strict handling to accept the lossy conversion.",
                warnings);
        }

        var result = await _styleService.SaveMergedDrawingInfoStyleAsync(
            resource,
            new MergedDrawingInfoStyleWrite
            {
                LayerId = storageLayerId.Value,
                MapLibreStyleJson = merged.MapLibreStyleJson,
                DrawingInfoJson = drawingInfoJson,
                ExpectedVersion = options.ExpectedVersion,
            },
            cancellationToken).ConfigureAwait(false);
        var combinedWarnings = CombineWarnings(warnings, result.UnsupportedSymbolizers);

        return result.Status switch
        {
            LayerStyleUpdateStatus.Updated => new OgcStyleUpdateResult(OgcStyleUpdateStatus.Updated, null, combinedWarnings)
            {
                StorageLayerId = storageLayerId.Value,
            },
            LayerStyleUpdateStatus.NotFound => new OgcStyleUpdateResult(OgcStyleUpdateStatus.NotFound, $"Style '{styleId}' not found."),
            LayerStyleUpdateStatus.PreconditionFailed => StaleWrite(),
            _ => new OgcStyleUpdateResult(OgcStyleUpdateStatus.Invalid, result.ErrorMessage ?? "drawingInfo is invalid.", combinedWarnings)
        };
    }

    // Phase 2 write path: update a standalone catalog style from a MapLibre document.
    // Applies the same validation POST does — a standalone style has no layer binding, so
    // the per-layer normalizer (which requires a Honua tile source) cannot be used.
    private async Task<OgcStyleUpdateResult> UpdateCatalogStyleAsync(
        string styleId,
        string mapLibreStyleJson,
        OgcStyleWriteOptions options,
        CancellationToken cancellationToken)
    {
        if (_independentStyleCatalog is null)
        {
            return new OgcStyleUpdateResult(OgcStyleUpdateStatus.NotFound, $"Style '{styleId}' not found.");
        }

        var existing = await _independentStyleCatalog.GetStyleAsync(styleId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return new OgcStyleUpdateResult(OgcStyleUpdateStatus.NotFound, $"Style '{styleId}' not found.");
        }

        if (!TryValidateStandaloneMapLibre(mapLibreStyleJson, options.Strict, out var error))
        {
            return new OgcStyleUpdateResult(OgcStyleUpdateStatus.Invalid, error);
        }

        var associatedLayerIds = await PersistCatalogStyleAsync(
            new CatalogStyleDocument { Existing = existing, MapLibreStyleJson = mapLibreStyleJson, ExpectedVersion = options.ExpectedVersion },
            cancellationToken).ConfigureAwait(false);
        return associatedLayerIds is not null
            ? new OgcStyleUpdateResult(OgcStyleUpdateStatus.Updated, null) { AssociatedLayerIds = associatedLayerIds }
            : NothingStored(styleId, options);
    }
}
