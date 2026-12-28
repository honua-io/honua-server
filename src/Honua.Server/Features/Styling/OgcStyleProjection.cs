// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Rendering;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Features.Styling;

internal sealed partial class OgcStyleProjection : IOgcStyleProjection
{
    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly ILayerStyleService _styleService;
    private readonly ILayerStyleCatalog _styleCatalog;
    private readonly IGeoServicesStyleConverter _geoServicesConverter;
    private readonly IStyleCatalog? _independentStyleCatalog;
    private readonly IMetadataV2StyleGraphSync? _styleGraphSync;
    private readonly ILogger _logger;

    public OgcStyleProjection(
        IMetadataV2GraphProvider graphProvider,
        ILayerStyleService styleService,
        ILayerStyleCatalog styleCatalog,
        IGeoServicesStyleConverter geoServicesConverter,
        IStyleCatalog? independentStyleCatalog = null,
        IMetadataV2StyleGraphSync? styleGraphSync = null,
        ILogger<OgcStyleProjection>? logger = null)
    {
        _logger = logger ?? NullLogger<OgcStyleProjection>.Instance;
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _styleService = styleService ?? throw new ArgumentNullException(nameof(styleService));
        _styleCatalog = styleCatalog ?? throw new ArgumentNullException(nameof(styleCatalog));
        _geoServicesConverter = geoServicesConverter ?? throw new ArgumentNullException(nameof(geoServicesConverter));
        _independentStyleCatalog = independentStyleCatalog;
        _styleGraphSync = styleGraphSync;
    }

    // Phase 2 write path: update a standalone catalog style from a GSR drawingInfo
    // renderer. The renderer is converted server-side (ADR-0002) and only the resulting
    // canonical MapLibre style is stored, so MapLibre stays the single source of truth and
    // the GSR encoding is re-derived on read.
    private async Task<OgcStyleUpdateResult> UpdateCatalogStyleFromDrawingInfoAsync(
        string styleId,
        JsonElement drawingInfo,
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

        // Both converters are geometry-driven. Resolve geometry from the bound resource;
        // trusting the submitted renderer could replace a point layer's canonical style
        // with a polygon fill (or another incompatible symbolizer family).
        var descriptor = StandaloneStyleDescriptor.FromMapLibre(styleId, existing.MapLibreStyleJson);
        if (!descriptor.IsBoundToStorageLayer)
        {
            return new OgcStyleUpdateResult(
                OgcStyleUpdateStatus.Invalid,
                "The stored style is not bound to a Honua layer, so an Esri drawingInfo update cannot preserve its source. Submit a MapLibre style document instead.");
        }

        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.Index.StorageBindingsByStorageLayerId.ContainsKey(descriptor.Id)
            || !snapshot.Index.ResourcesByStorageLayerId.TryGetValue(descriptor.Id, out var resource))
        {
            return new OgcStyleUpdateResult(
                OgcStyleUpdateStatus.Invalid,
                "The stored style references a source that is not an existing Honua layer, so an Esri drawingInfo update cannot preserve its source. Submit a MapLibre style document instead.");
        }

        var geometryType = resource.ReadGeometryType();
        if (geometryType == MetadataV2GeometryType.None)
        {
            return new OgcStyleUpdateResult(
                OgcStyleUpdateStatus.Invalid,
                "The bound layer's geometry type could not be determined, so an Esri drawingInfo update cannot be converted safely.");
        }

        if (LayerRendererValidation.FindProblem(drawingInfo, resource) is { } rendererProblem)
        {
            return new OgcStyleUpdateResult(OgcStyleUpdateStatus.Invalid, rendererProblem);
        }

        StandaloneStyleDescriptor.TryInferConsistentGeometryType(drawingInfo, out _, out var hasUnsupportedRendererContent, out _);

        var conversion = _geoServicesConverter.Convert(drawingInfo, descriptor.Id, styleId, geometryType);
        var merged = DrawingInfoStyleMerger.Merge(new DrawingInfoStyleMergeRequest
        {
            ExistingMapLibreStyleJson = existing.MapLibreStyleJson,
            ConvertedMapLibreStyleJson = conversion.MapLibreStyleJson,
            DrawingInfo = drawingInfo,
            Layer = descriptor with { GeometryType = geometryType },
        });

        var warningList = conversion.Unsupported
            .Concat(merged.Warnings)
            .Select(u => $"{u.Code} ({u.SymbolizerType}): {u.Guidance}")
            .ToList();
        if (hasUnsupportedRendererContent)
        {
            warningList.Add("unsupported-renderer-content (renderer): Renderer content is incomplete or uses an unsupported Esri symbol type.");
        }

        var warnings = warningList.Count == 0 ? null : warningList.ToArray();

        // Strict: never persist a lossy conversion — reject so the operator can adjust the renderer.
        if (options.Strict && warnings is { Length: > 0 })
        {
            return new OgcStyleUpdateResult(
                OgcStyleUpdateStatus.Invalid,
                "The renderer uses features the canonical MapLibre style cannot represent. Resubmit without strict handling to accept the lossy conversion.",
                warnings);
        }

        var associatedLayerIds = await PersistCatalogStyleAsync(
            new CatalogStyleDocument { Existing = existing, MapLibreStyleJson = merged.MapLibreStyleJson, ExpectedVersion = options.ExpectedVersion },
            cancellationToken).ConfigureAwait(false);
        return associatedLayerIds is not null
            ? new OgcStyleUpdateResult(OgcStyleUpdateStatus.Updated, null, warnings) { AssociatedLayerIds = associatedLayerIds }
            : NothingStored(styleId, options);
    }

    // Lightweight validation for a standalone (not-yet-layer-bound) MapLibre style.
    // Unlike the per-layer normalizer, it does not require a Honua tile source binding,
    // since a standalone catalog style is decoupled from any layer; binding (and the
    // stricter normalization) happens when the style is associated with a layer.
    private static bool TryValidateStandaloneMapLibre(string mapLibreStyleJson, bool strict, out string? error)
    {
        error = null;
        try
        {
            using var document = JsonDocument.Parse(mapLibreStyleJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "MapLibre style must be a JSON object.";
                return false;
            }

            if (LooksLikeEsriDrawingInfo(root))
            {
                error = "The request body appears to be an Esri drawingInfo document, which cannot be stored as MapLibre. Use a drawingInfo-capable operation with Content-Type: application/vnd.esri.drawinginfo+json, or submit a standalone MapLibre style.";
                return false;
            }

            if (strict && !MapLibreStyleNormalizer.TryValidateStandalone(root, out error))
            {
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            error = "MapLibre style is not valid JSON.";
            return false;
        }
    }

    private static bool LooksLikeEsriDrawingInfo(JsonElement root)
    {
        if (root.TryGetProperty("version", out _) || root.TryGetProperty("layers", out _))
        {
            return false;
        }

        return root.TryGetProperty("renderer", out var renderer)
            && renderer.ValueKind == JsonValueKind.Object;
    }
}

internal static class OgcStyleMediaTypes
{
    public const string GlStyle = "application/vnd.mapbox.style+json";
    public const string Sld10 = "application/vnd.ogc.sld+xml;version=1.0";
    public const string Sld11 = "application/vnd.ogc.sld+xml;version=1.1";
    public const string GeoServicesDrawingInfo = "application/vnd.esri.drawinginfo+json";
}
