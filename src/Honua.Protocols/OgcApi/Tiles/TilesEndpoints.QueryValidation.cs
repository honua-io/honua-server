// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Tiles.Services;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Geometries;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.SharedCaching;
using Honua.Protocols.Ogc.Api.Tiles.Models;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetTopologySuite;
using NetTopologySuite.Geometries;
using SkiaSharp;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.Ogc.Api.Tiles;

internal static partial class TilesEndpoints
{
    private static TileRequestLayer? CreateTileRequestLayer(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        MetadataV2Service service,
        MetadataV2Object resource)
    {
        var storageLayerId = snapshot.ResolveStorageLayerId(publication) ?? snapshot.ResolveStorageLayerId(resource);
        if (!storageLayerId.HasValue)
        {
            return null;
        }

        var publicLayerId = publication.LayerIndex ?? storageLayerId.Value;
        var collectionId = ResolveCollectionId(snapshot, publication, resource);
        var displayName = DescriptiveMetadataResolver.DatasetTitle(resource, publication);
        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = $"Layer {publicLayerId}";
        }

        return new TileRequestLayer(
            collectionId,
            publicLayerId,
            storageLayerId.Value,
            displayName,
            DescriptiveMetadataResolver.DatasetDescription(resource, publication),
            resource,
            publication,
            service,
            snapshot);
    }

    private static async Task<TileFeatureReaderResolution> ResolveFeatureReaderAsync(
        TileRequestLayer layer,
        IFeatureReader fallbackReader,
        FeatureProviderQueryRouter? providerQueryRouter,
        CancellationToken cancellationToken)
        => await new TileFeatureProviderResolver(providerQueryRouter).ResolveFeatureReaderWithStorageAsync(
            layer.Snapshot,
            layer.Service,
            layer.Resource,
            layer.Publication,
            layer.StorageLayerId,
            fallbackReader,
            layer.SpatialReferenceSrid,
            cancellationToken).ConfigureAwait(false);

    private static async Task<bool> SupportsVectorTilesAsync(
        TileRequestLayer layer,
        HttpContext context,
        CancellationToken cancellationToken)
        => await new TileFeatureProviderResolver(
            context.RequestServices.GetService<FeatureProviderQueryRouter>()).SupportsVectorTilesAsync(
            layer.Snapshot,
            layer.Service,
            layer.Resource,
            layer.Publication,
            layer.StorageLayerId,
            cancellationToken).ConfigureAwait(false);

    private static async Task<(ITileProvider? Provider, IResult? Error)> ResolveTileProviderAsync(
        HttpContext context,
        TileRequestLayer layer,
        ITileProvider fallbackProvider,
        FeatureProviderQueryRouter? providerQueryRouter,
        CancellationToken cancellationToken)
    {
        var resolution = await new TileFeatureProviderResolver(providerQueryRouter).ResolveTileProviderAsync(
            new MetadataV2ServiceLayerTriple(layer.Service, layer.Publication, layer.Resource) { Snapshot = layer.Snapshot, StorageLayerId = layer.StorageLayerId },
            fallbackProvider,
            cancellationToken).ConfigureAwait(false);

        if (resolution.Provider is not null)
        {
            return (resolution.Provider, null);
        }

        return (null, StandardErrorHelpers.CreateNotImplemented(
            context,
            $"Collection '{layer.CollectionId}' is backed by data provider '{resolution.UnsupportedProviderName}', " +
            "which does not support vector tile generation."));
    }

    private static string ResolveCollectionId(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        MetadataV2Object resource)
    {
        var collectionId = LayerValidationHelpers.AdvertisedCollectionId(snapshot, publication, resource);
        return string.IsNullOrWhiteSpace(collectionId) ? resource.Metadata.Id : collectionId;
    }

    private static string BuildDatasetTitleBase(TileRequestLayer[] layers)
    {
        if (layers.Length == 1)
        {
            return layers[0].DisplayName;
        }

        return "Dataset";
    }

    private static string BuildCollectionsQuerySuffix(string? requestedCollections, TileRequestLayer[] layers)
    {
        if (string.IsNullOrWhiteSpace(requestedCollections))
        {
            return string.Empty;
        }

        var canonicalCollections = string.Join(
            ",",
            layers.Select(layer => Uri.EscapeDataString(layer.CollectionId)));
        return $"?collections={canonicalCollections}";
    }

    // Over the PNG composite cap an unfiltered template would always fail, so it names the first
    // maxCollections distinct ids that survive the comma-split collections parser.
    internal static string BuildDatasetTileQuerySuffix(
        string? requestedCollections,
        IReadOnlyList<string> orderedCollectionIds,
        int maxCollections)
    {
        var unfiltered = string.IsNullOrWhiteSpace(requestedCollections);
        if (orderedCollectionIds.Count == 0 || (unfiltered && orderedCollectionIds.Count <= maxCollections))
        {
            return string.Empty;
        }

        var advertised = unfiltered
            ? orderedCollectionIds
                .Where(id => !id.Contains(',', StringComparison.Ordinal))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(maxCollections)
            : orderedCollectionIds;
        return $"?collections={string.Join(",", advertised.Select(Uri.EscapeDataString))}";
    }

    internal static string DescribeDatasetTiles(string? requestedCollections, int collectionCount, int maxCollections)
        => string.IsNullOrWhiteSpace(requestedCollections) && collectionCount > maxCollections
            ? $"Dataset tiles across {collectionCount} collections. The tile template covers the first {maxCollections}; use the collections parameter to choose up to {maxCollections}."
            : $"Dataset tiles across {collectionCount} collections.";

    private static string? ExtractCollectionId(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        const string marker = "/collections/";
        var index = trimmed.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index >= 0)
        {
            trimmed = trimmed[(index + marker.Length)..];
        }

        trimmed = trimmed.TrimEnd('/');
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static bool HasEmptyCommaSeparatedToken(string value)
        => value.Split(',', StringSplitOptions.None).Any(token => token.Trim().Length == 0);

    private static IResult? ValidateTileQueryParameters(
        HttpContext context,
        TileRequestLayer[] layers,
        string? datetime,
        string? subset,
        string? crs,
        string? subsetCrs,
        TileMatrixSetEntry tileMatrixSetEntry,
        out IReadOnlyDictionary<int, TemporalFilter?> temporalFilters,
        out IReadOnlyDictionary<int, VerticalSelection?> verticalSelections)
    {
        var parsedTemporalFilters = new Dictionary<int, TemporalFilter?>(layers.Length);
        temporalFilters = parsedTemporalFilters;
        var parsedVerticalSelections = new Dictionary<int, VerticalSelection?>(layers.Length);
        verticalSelections = parsedVerticalSelections;

        // A `subset` value is now accepted only when it selects the vertical (elevation)
        // axis — `subset=Z(...)` / `subset=elevation(...)`. Any other axis (or a malformed
        // vertical value) must STILL return 400: this preserves the CITE Tiles 16/16
        // "unknown subset axis is rejected" assertion. The accepted vertical selection is
        // recorded per-layer (parallel to the temporal filters) but is not yet applied to
        // the render — see the documented divergence at the raster/vector dispatch below.
        VerticalSelection? requestedVerticalSelection = null;
        if (!string.IsNullOrWhiteSpace(subset))
        {
            var isVertical = OgcVerticalSelectionParser.TryParseTilesSubset(
                subset,
                out requestedVerticalSelection,
                out var isVerticalAxis,
                out var subsetError);
            if (!isVerticalAxis)
            {
                // Unknown / non-vertical axis (e.g. E(0:1)): unchanged blanket reject.
                return StandardErrorHelpers.CreateBadRequest(context, "The subset parameter is not supported.");
            }

            if (!isVertical)
            {
                // Vertical axis but malformed / out-of-form value: reject with the parser detail.
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    subsetError ?? "Invalid vertical subset value.");
            }
        }

        if (!IsSupportedCrs(crs, tileMatrixSetEntry))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                $"Unsupported crs '{crs}'. Only the CRS matching the tile matrix set is supported.");
        }

        if (!IsSupportedCrs(subsetCrs, tileMatrixSetEntry))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                $"Unsupported subset-crs '{subsetCrs}'. Only the CRS matching the tile matrix set is supported.");
        }

        var entitlementChecked = false;
        foreach (var layer in layers)
        {
            if (!OgcTemporalFilterParser.TryParse(datetime, layer.Resource, out var temporalFilter, out var errorMessage))
            {
                var detail = layers.Length > 1
                    ? $"Collection '{layer.CollectionId}' cannot satisfy the requested datetime filter. {errorMessage ?? "Invalid datetime parameter."}"
                    : errorMessage ?? "Invalid datetime parameter.";
                return StandardErrorHelpers.CreateBadRequest(context, detail);
            }

            // Time-filtered tiles are a Pro capability. Mirror the GeoServices
            // FeatureServer tile gate (temporal.time-series-tiles), enforced
            // only when the datetime parameter produces an actual filter.
            if (temporalFilter is not null && !entitlementChecked)
            {
                var entitlementError = LicenseGate.RequireEntitlement(
                    context,
                    "temporal.time-series-tiles",
                    "Time-filtered vector tiles");
                if (entitlementError is not null)
                {
                    return entitlementError;
                }

                entitlementChecked = true;
            }

            parsedTemporalFilters[layer.StorageLayerId] = temporalFilter.IncludingUndated();

            // Record the requested vertical selection for every layer in the request,
            // parallel to the temporal filter. Recorded only — no per-layer elevation
            // validation against advertised values exists yet (the datacube vertical
            // extent is deferred).
            parsedVerticalSelections[layer.StorageLayerId] = requestedVerticalSelection;
        }

        return null;
    }


    private static TemporalFilter? GetTemporalFilterForLayer(
        TileRequestLayer layer,
        IReadOnlyDictionary<int, TemporalFilter?> temporalFilters)
        => temporalFilters.TryGetValue(layer.StorageLayerId, out var temporalFilter) ? temporalFilter : null;

    private static VerticalSelection? GetVerticalSelectionForLayer(
        TileRequestLayer layer,
        IReadOnlyDictionary<int, VerticalSelection?> verticalSelections)
        => verticalSelections.TryGetValue(layer.StorageLayerId, out var verticalSelection) ? verticalSelection : null;

    private static bool IsSupportedCrs(string? crs, TileMatrixSetEntry tileMatrixSetEntry)
    {
        if (string.IsNullOrWhiteSpace(crs))
        {
            return true;
        }

        var trimmed = crs.Trim();
        var normalized = OgcFeaturesUtilities.NormalizeCrsUri(trimmed);

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epsg))
        {
            normalized = $"http://www.opengis.net/def/crs/EPSG/0/{epsg}";
        }

        // Built-in gridsets keep their exact accepted-CRS sets so the CITE Tiles assertions and
        // existing snapshot guards stay byte-identical.
        if (tileMatrixSetEntry.IsBuiltIn)
        {
            if (OgcTilesUtilities.IsWorldCrs84Quad(tileMatrixSetEntry.Id))
            {
                return string.Equals(normalized, OgcTilesUtilities.Crs84, StringComparison.OrdinalIgnoreCase)
                       || string.Equals(normalized, "http://www.opengis.net/def/crs/EPSG/0/4326", StringComparison.OrdinalIgnoreCase)
                       || string.Equals(normalized, "http://www.opengis.net/def/crs/OGC/1.3/CRS84", StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(normalized, OgcTilesUtilities.WebMercatorCrs, StringComparison.OrdinalIgnoreCase);
        }

        // Custom gridset: tiles are delivered in the gridset CRS, so accept the gridset's
        // own CRS URI or the equivalent EPSG code form.
        if (string.Equals(normalized, tileMatrixSetEntry.Crs, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(
            normalized,
            $"http://www.opengis.net/def/crs/EPSG/0/{tileMatrixSetEntry.Srid}",
            StringComparison.OrdinalIgnoreCase);
    }

    private static IResult CreateFormatError(HttpContext context, string? formatParameter)
    {
        if (string.IsNullOrWhiteSpace(formatParameter))
        {
            return StandardErrorHelpers.CreateNotAcceptable(context, "Requested format is not acceptable.");
        }

        var normalized = formatParameter.Trim().ToLowerInvariant();
        var detail = normalized switch
        {
            "geojson" => "GeoJSON format is only supported for feature content.",
            "gml" => "GML format is only supported for feature content.",
            "xml" => "GML format is only supported for feature content.",
            _ => $"Unsupported format '{formatParameter}'."
        };

        return StandardErrorHelpers.CreateBadRequest(context, detail);
    }

    private static bool TryRequireTenantContext(HttpContext context, out IResult? error)
    {
        var tenantContext = context.RequestServices.GetService<ITenantContext>();
        if (tenantContext is not null && tenantContext.RequireTenantId(out var tenantId, out _))
        {
            Activity.Current?.SetTag("honua.tenant_id", tenantId);
            error = null;
            return true;
        }

        error = StandardErrorHelpers.CreateForbidden(
            context,
            "Tenant context is required to access tiles.");
        return false;
    }
}
