// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Rendering;

namespace Honua.Server.Features.Styling;

internal sealed partial class OgcStyleProjection
{
    private async Task<OgcStylesheet?> GetCatalogStylesheetAsync(
        string styleId,
        OgcStyleEncoding encoding,
        CancellationToken cancellationToken)
    {
        if (_independentStyleCatalog is null)
        {
            return null;
        }

        var style = await _independentStyleCatalog.GetStyleAsync(styleId, cancellationToken).ConfigureAwait(false);
        if (style is null || string.IsNullOrWhiteSpace(style.MapLibreStyleJson))
        {
            return null;
        }

        return VersionedCatalogSheet(style, encoding);
    }

    private static OgcStylesheet? VersionedCatalogSheet(StyleCatalogRecord style, OgcStyleEncoding encoding)
    {
        var canonical = style.MapLibreStyleJson;
        if (encoding == OgcStyleEncoding.GlStyle)
        {
            return Stamp(new OgcStylesheet(canonical, OgcStyleMediaTypes.GlStyle, encoding), style.StyleVersion, canonical);
        }

        if (encoding == OgcStyleEncoding.GeoServicesDrawingInfo)
        {
            // ADR-0002: the canonical document is the stored MapLibre style, so the GSR
            // renderer is always back-generated from it here rather than served from the
            // catalog's cached drawingInfo column — a cache written by an earlier edit must
            // never shadow the canonical style a later MapLibre PUT replaced it with.
            var descriptor = StandaloneStyleDescriptor.FromMapLibre(style.StyleId, canonical);
            var drawingInfoJson = MapLibreToGeoServicesConverter.Convert(canonical, descriptor);
            return Stamp(
                new OgcStylesheet(drawingInfoJson, OgcStyleMediaTypes.GeoServicesDrawingInfo, encoding),
                style.StyleVersion,
                canonical);
        }

        return Stamp(DeriveSldFromMapLibre(canonical, style.StyleId, encoding), style.StyleVersion, canonical);
    }

    public async Task<OgcStyleMetadata?> GetStyleMetadataAsync(
        string styleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);

        var (resource, storageLayerId, _) = await ResolveStyledResourceAsync(styleId, cancellationToken).ConfigureAwait(false);
        if (resource is null || !storageLayerId.HasValue)
        {
            return await GetCatalogStyleMetadataAsync(styleId, cancellationToken).ConfigureAwait(false);
        }

        var stored = await _styleCatalog.GetLayerStyleAsync(storageLayerId.Value, cancellationToken).ConfigureAwait(false);
        if (stored is null || string.IsNullOrWhiteSpace(stored.MapLibreStyleJson))
        {
            // An unstyled feature collection still publishes its layer default (see
            // ListStylesAsync); it has no revision until the first PUT.
            var catalogMetadata = await GetCatalogStyleMetadataAsync(styleId, cancellationToken).ConfigureAwait(false);
            return catalogMetadata is not null || !PublishesLayerDefault(resource)
                ? catalogMetadata
                : new OgcStyleMetadata(
                    styleId,
                    ResolveTitle(resource),
                    resource.Metadata.Description,
                    resource.Metadata.Keywords,
                    resource.Metadata.License,
                    Version: null);
        }

        var version = stored.StyleVersion > 0
            ? stored.StyleVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;

        return new OgcStyleMetadata(
            styleId,
            ResolveTitle(resource),
            resource.Metadata.Description,
            resource.Metadata.Keywords,
            resource.Metadata.License,
            version);
    }

    private async Task<OgcStyleMetadata?> GetCatalogStyleMetadataAsync(string styleId, CancellationToken cancellationToken)
    {
        if (_independentStyleCatalog is null)
        {
            return null;
        }

        var style = await _independentStyleCatalog.GetStyleAsync(styleId, cancellationToken).ConfigureAwait(false);
        if (style is null)
        {
            return null;
        }

        var version = style.StyleVersion > 0
            ? style.StyleVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;

        return new OgcStyleMetadata(
            style.StyleId,
            string.IsNullOrWhiteSpace(style.Title) ? style.StyleId : style.Title!,
            style.Description,
            Array.Empty<string>(),
            License: null,
            version);
    }

    // A catalog style whose id is not a collection name may be a mirrored layer default. These
    // per-layer defaults are stored as "style-layer-{id}" at ordinal zero and listed
    // through this surface. Only that reserved mirror writes through to the canonical per-layer
    // store; ordinary associated styles remain independently editable catalog records.
    private async Task<(MetadataV2Object Resource, int StorageLayerId)?> ResolveMirroredLayerStyleAsync(
        string styleId,
        CancellationToken cancellationToken)
    {
        if (_independentStyleCatalog is null
            || !TryParseMirroredStyleId(styleId, out var storageLayerId))
        {
            return null;
        }

        var associations = await _independentStyleCatalog.ListAssociationsAsync(cancellationToken).ConfigureAwait(false);
        if (!associations.Any(candidate =>
                candidate.LayerId == storageLayerId
                && candidate.Ordinal == 0
                && string.Equals(candidate.StyleId, styleId, StringComparison.Ordinal)))
        {
            return null;
        }

        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        return snapshot.Index.ResourcesByStorageLayerId.TryGetValue(storageLayerId, out var resource) && resource is not null
            ? (resource, storageLayerId)
            : null;
    }

    private static bool TryParseMirroredStyleId(string styleId, out int storageLayerId)
    {
        const string mirroredStylePrefix = "style-layer-";
        storageLayerId = 0;
        return styleId.StartsWith(mirroredStylePrefix, StringComparison.Ordinal)
            && int.TryParse(
                styleId.AsSpan(mirroredStylePrefix.Length),
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out storageLayerId)
            && string.Equals(
                styleId,
                mirroredStylePrefix + storageLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.Ordinal);
    }

    private async Task<(MetadataV2Object? Resource, int? StorageLayerId, MetadataV2GraphSnapshot Snapshot)> ResolveResourceAsync(
        string styleId,
        CancellationToken cancellationToken)
    {
        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var resource = LayerStyleIds.Resolve(snapshot, styleId);
        return resource is null
            ? (null, null, snapshot)
            : (resource, snapshot.ResolveStorageLayerId(resource), snapshot);
    }

    private async Task<(MetadataV2Object? Resource, int? StorageLayerId, MetadataV2GraphSnapshot Snapshot)> ResolveStyledResourceAsync(
        string styleId,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveResourceAsync(styleId, cancellationToken).ConfigureAwait(false);
        if (_independentStyleCatalog is null || TryParseMirroredStyleId(styleId, out _))
        {
            return resolved;
        }

        var catalogStyle = await _independentStyleCatalog
            .GetStyleAsync(styleId, cancellationToken)
            .ConfigureAwait(false);
        return catalogStyle is null
            ? resolved
            : (null, null, resolved.Snapshot);
    }

    private static string ResolveTitle(MetadataV2Object resource)
        => resource.Metadata.Title
            ?? (string.IsNullOrWhiteSpace(resource.Metadata.Name) ? "Style" : resource.Metadata.Name);
}
