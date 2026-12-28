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
    private static IEnumerable<TileSetItem> BuildDatasetTileSetItems(
        string titleBase,
        string baseUrl,
        TileLimits tileLimits,
        string querySuffix,
        string tileQuerySuffix,
        bool advertiseVectorTiles,
        ITileMatrixSetRegistry? registry = null)
    {
        foreach (var descriptor in OgcTileMatrixSetDescriptors.Supported)
        {
            yield return BuildTileSetItemCore(
                $"{titleBase} ({descriptor.Id})",
                $"{baseUrl}/ogc/tiles/tiles/{descriptor.Id}{querySuffix}",
                $"{baseUrl}/ogc/tiles/tiles/{descriptor.Id}/{{tileMatrix}}/{{tileRow}}/{{tileCol}}{tileQuerySuffix}",
                $"{baseUrl}/ogc/tiles/tileMatrixSets/{descriptor.Id}",
                "Dataset tileset metadata",
                tileLimits,
                descriptor,
                advertiseVectorTiles);
        }

        // Append any operator-defined custom gridsets after the two built-ins. Default
        // deployments configure none, so the CITE snapshot list output stays byte-identical.
        foreach (var (entry, geometry) in EnumerateCustomGrids(registry, tileLimits))
        {
            yield return BuildCustomTileSetItem(
                $"{titleBase} ({entry.Id})",
                $"{baseUrl}/ogc/tiles/tiles/{entry.Id}{querySuffix}",
                $"{baseUrl}/ogc/tiles/tiles/{entry.Id}/{{tileMatrix}}/{{tileRow}}/{{tileCol}}{tileQuerySuffix}",
                $"{baseUrl}/ogc/tiles/tileMatrixSets/{entry.Id}",
                "Dataset tileset metadata",
                entry,
                geometry,
                advertiseVectorTiles);
        }
    }

    private static IEnumerable<TileSetItem> BuildTileSetItems(
        TileRequestLayer layer,
        string baseUrl,
        TileLimits tileLimits,
        bool advertiseVectorTiles,
        string? encodedCollectionId = null,
        ITileMatrixSetRegistry? registry = null)
    {
        var collectionId = encodedCollectionId ?? Uri.EscapeDataString(layer.CollectionId);

        foreach (var descriptor in OgcTileMatrixSetDescriptors.Supported)
        {
            var href = $"{baseUrl}/ogc/tiles/collections/{collectionId}/tiles/{descriptor.Id}";
            yield return BuildTileSetItemCore(
                $"{layer.DisplayName} ({descriptor.Id})",
                href,
                $"{href}/{{tileMatrix}}/{{tileRow}}/{{tileCol}}",
                $"{baseUrl}/ogc/tiles/tileMatrixSets/{descriptor.Id}",
                "Tileset metadata",
                tileLimits,
                descriptor,
                advertiseVectorTiles);
        }

        // Append any operator-defined custom gridsets after the two built-ins. Default
        // deployments configure none, so the CITE snapshot list output stays byte-identical.
        foreach (var (entry, geometry) in EnumerateCustomGrids(registry, tileLimits))
        {
            var href = $"{baseUrl}/ogc/tiles/collections/{collectionId}/tiles/{entry.Id}";
            yield return BuildCustomTileSetItem(
                $"{layer.DisplayName} ({entry.Id})",
                href,
                $"{href}/{{tileMatrix}}/{{tileRow}}/{{tileCol}}",
                $"{baseUrl}/ogc/tiles/tileMatrixSets/{entry.Id}",
                "Tileset metadata",
                entry,
                geometry,
                advertiseVectorTiles);
        }
    }

    // Yields each registered custom (non-built-in) gridset paired with its resolved geometry.
    private static IEnumerable<(TileMatrixSetEntry Entry, GridGeometry? Geometry)> EnumerateCustomGrids(
        ITileMatrixSetRegistry? registry,
        TileLimits tileLimits)
    {
        if (registry is null)
        {
            yield break;
        }

        var maxLevel = Math.Max(0, tileLimits.MaxTileZoom);
        foreach (var entry in registry.All)
        {
            if (entry.IsBuiltIn)
            {
                continue;
            }

            yield return registry.TryGetGeometry(entry.Id, maxLevel, out var geometry)
                ? (entry, geometry)
                : (entry, null);
        }
    }

    private static TileSetItem BuildCustomTileSetItem(
        string title,
        string tilesetHref,
        string tileTemplate,
        string tileMatrixSetHref,
        string selfLinkTitle,
        TileMatrixSetEntry entry,
        GridGeometry? geometry,
        bool advertiseVectorTiles)
    {
        var matrixLimits = geometry is { } resolved
            ? OgcTilesUtilities.BuildTileMatrixSetLimits(resolved)
            : ImmutableArray<TileMatrixSetLimit>.Empty;
        var itemMediaType = advertiseVectorTiles ? MediaTypes.Mvt : MediaTypes.Png;
        var itemTitle = advertiseVectorTiles ? "Vector tiles" : "PNG tiles";
        var itemHref = advertiseVectorTiles
            ? tileTemplate
            : $"{tileTemplate}{(tileTemplate.Contains('?', StringComparison.Ordinal) ? "&" : "?")}f=png";

        var links = ImmutableArray.Create(
            Link.Create(
                href: tilesetHref,
                rel: RelationTypes.Self,
                type: MediaTypes.Json,
                title: selfLinkTitle),
            new Link
            {
                Href = itemHref,
                Rel = "item",
                Type = itemMediaType,
                Title = itemTitle,
                Templated = true
            },
            Link.Create(
                href: tileMatrixSetHref,
                rel: RelationTypes.TilingScheme,
                type: MediaTypes.Json,
                title: "Tile matrix set definition"));

        return new TileSetItem
        {
            Title = title,
            DataType = advertiseVectorTiles ? "vector" : "map",
            Crs = entry.Crs,
            TileMatrixSetId = entry.Id,
            TileMatrixSetUri = entry.Uri,
            TileMatrixSetLimits = matrixLimits,
            Links = links
        };
    }

    private static TileSetItem BuildTileSetItemCore(
        string title,
        string tilesetHref,
        string tileTemplate,
        string tileMatrixSetHref,
        string selfLinkTitle,
        TileLimits tileLimits,
        OgcTileMatrixSetDescriptor descriptor,
        bool advertiseVectorTiles = true)
    {
        var isGeographic = OgcTilesUtilities.IsWorldCrs84Quad(descriptor.Id);
        var matrixLimits = isGeographic
            ? OgcTilesUtilities.BuildWorldCrs84QuadLimits(tileLimits)
            : BuildTileMatrixSetLimits(tileLimits);
        var itemMediaType = advertiseVectorTiles ? MediaTypes.Mvt : MediaTypes.Png;
        var itemTitle = advertiseVectorTiles ? "Vector tiles" : "PNG tiles";
        var itemHref = advertiseVectorTiles
            ? tileTemplate
            : $"{tileTemplate}{(tileTemplate.Contains('?', StringComparison.Ordinal) ? "&" : "?")}f=png";

        var links = ImmutableArray.Create(
            Link.Create(
                href: tilesetHref,
                rel: RelationTypes.Self,
                type: MediaTypes.Json,
                title: selfLinkTitle),
            new Link
            {
                Href = itemHref,
                Rel = "item",
                Type = itemMediaType,
                Title = itemTitle,
                Templated = true
            },
            Link.Create(
                href: tileMatrixSetHref,
                rel: RelationTypes.TilingScheme,
                type: MediaTypes.Json,
                title: "Tile matrix set definition"));

        return new TileSetItem
        {
            Title = title,
            DataType = advertiseVectorTiles ? "vector" : "map",
            Crs = descriptor.Crs,
            TileMatrixSetId = descriptor.Id,
            TileMatrixSetUri = descriptor.Uri,
            TileMatrixSetLimits = matrixLimits,
            Links = links
        };
    }

    private static TileSet BuildTileset(
        string titleBase,
        string tilesetHref,
        string tileTemplate,
        string tileMatrixSetHref,
        string geodataHref,
        string geodataTitle,
        string? description,
        TileLimits tileLimits,
        string tileMatrixSetId,
        bool advertiseVectorTiles = true,
        TileMatrixSetEntry? customEntry = null,
        GridGeometry? customGeometry = null)
    {
        // Built-in gridsets (WebMercatorQuad / WorldCRS84Quad) keep the exact static-descriptor +
        // formula-driven limit path so the per-dataset/per-collection tileset documents stay
        // byte-identical for the CITE snapshots. A custom (operator-defined) gridset is advertised
        // from its registered TileMatrixSetEntry (CRS/URI) and its own grid geometry (full-coverage
        // per-level limits).
        string crs;
        string uri;
        ImmutableArray<TileMatrixSetLimit> matrixLimits;
        if (customEntry is { IsBuiltIn: false } entry)
        {
            crs = entry.Crs;
            uri = entry.Uri;
            matrixLimits = customGeometry is { } geometry
                ? OgcTilesUtilities.BuildTileMatrixSetLimits(geometry)
                : ImmutableArray<TileMatrixSetLimit>.Empty;
        }
        else
        {
            if (!OgcTileMatrixSetDescriptors.TryGet(tileMatrixSetId, out var descriptor))
            {
                throw new InvalidOperationException($"Unsupported tile matrix set '{tileMatrixSetId}'.");
            }

            crs = descriptor.Crs;
            uri = descriptor.Uri;
            var isGeographic = OgcTilesUtilities.IsWorldCrs84Quad(tileMatrixSetId);
            matrixLimits = isGeographic
                ? OgcTilesUtilities.BuildWorldCrs84QuadLimits(tileLimits)
                : BuildTileMatrixSetLimits(tileLimits);
        }

        var itemMediaType = advertiseVectorTiles ? MediaTypes.Mvt : MediaTypes.Png;
        var itemTitle = advertiseVectorTiles ? "Vector tiles" : "PNG tiles";
        var itemHref = advertiseVectorTiles
            ? tileTemplate
            : $"{tileTemplate}{(tileTemplate.Contains('?', StringComparison.Ordinal) ? "&" : "?")}f=png";

        var links = ImmutableArray.Create(
            Link.Create(
                href: tilesetHref,
                rel: RelationTypes.Self,
                type: MediaTypes.Json,
                title: $"{titleBase} tileset"),
            new Link
            {
                Href = itemHref,
                Rel = "item",
                Type = itemMediaType,
                Title = itemTitle,
                Templated = true
            },
            Link.Create(
                href: tileMatrixSetHref,
                rel: RelationTypes.TilingScheme,
                type: MediaTypes.Json,
                title: "Tile matrix set definition"),
            Link.Create(
                href: geodataHref,
                rel: RelationTypes.Geodata,
                type: MediaTypes.Json,
                title: geodataTitle)
        );

        return new TileSet
        {
            Title = $"{titleBase} ({tileMatrixSetId})",
            Description = description,
            DataType = advertiseVectorTiles ? "vector" : "map",
            Crs = crs,
            TileMatrixSetId = tileMatrixSetId,
            TileMatrixSetUri = uri,
            TileMatrixSetLimits = matrixLimits,
            Links = links,
            MediaTypes = advertiseVectorTiles
                ? ImmutableArray.Create(MediaTypes.Mvt, MediaTypes.Png)
                : ImmutableArray.Create(MediaTypes.Png)
        };
    }

    private static IResult BuildTilesetsListResponse(
        HttpRequest request,
        string tilesetsPath,
        string parentHref,
        string parentTitle,
        ImmutableArray<TileSetItem> tilesets,
        string outputFormat)
    {
        var links = OgcCommonUtilities.BuildFormatLinks(
                request,
                tilesetsPath,
                outputFormat,
                OgcCommonUtilities.MetadataFormats,
                "Tilesets")
            .ToBuilder();

        links.Add(Link.Create(
            href: parentHref,
            rel: "parent",
            type: MediaTypes.Json,
            title: parentTitle));

        var response = new TileSetsList
        {
            Tilesets = tilesets,
            Links = links.ToImmutable()
        };

        return OgcCommonUtilities.FormatMetadataResponse(response, OgcTilesJsonContext.Default.TileSetsList, outputFormat, "Tilesets");
    }

    private static ImmutableArray<TileMatrixSetLimit> BuildTileMatrixSetLimits(TileLimits limits)
        => OgcTilesUtilities.BuildWebMercatorQuadLimits(limits);
}
