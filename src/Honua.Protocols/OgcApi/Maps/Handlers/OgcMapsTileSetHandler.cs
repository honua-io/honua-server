// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Maps.Models;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Logging;

namespace Honua.Protocols.Ogc.Api.Maps.Handlers;

internal sealed class OgcMapsTileSetHandler
{
    private const string OgcApiTilesProtocol = "OGC-API-Tiles";

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly ILogger<OgcMapsTileSetHandler> _logger;

    public OgcMapsTileSetHandler(
        IMetadataV2GraphProvider graphProvider,
        ILogger<OgcMapsTileSetHandler> logger)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IResult> GetMapTileSetsAsync(
        RequestedMapCollection requested,
        HttpContext? context = null,
        CancellationToken cancellationToken = default)
    {
        var layerId = requested.LayerId;
        using var scope = HonuaTelemetryScope.StartFeature(
            "metadata",
            HonuaTelemetry.Protocols.OgcMaps,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "get-map-tile-sets");

        try
        {
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var (collection, accessError) = await OgcMapsResourceResolver.ResolveAuthorizedCollectionAsync(
                snapshot, (requested, context, _logger), cancellationToken).ConfigureAwait(false);
            if (accessError is not null)
            {
                return accessError;
            }
            var (resource, service) = collection!;
            var collectionId = CollectionIdOf(snapshot, requested);

            var basePathPrefix = ResolveBasePathPrefix(context);
            var relativeTilesListPath = $"/ogc/maps/collections/{collectionId}/map/tiles";
            var tilesListPath = BuildPath(basePathPrefix, relativeTilesListPath);
            var tileMatrixSetBasePath = BuildPath(basePathPrefix, "/ogc/tiles/tileMatrixSets");
            var includeOgcTilesLinks = IsOgcApiTilesEnabled(service, collection.Source?.Publication);
            var tileSets = BuildTileSets((layerId, collectionId), resource.Metadata.Name, basePathPrefix, tileMatrixSetBasePath, includeOgcTilesLinks);

            var response = new TileSetsList
            {
                Tilesets = tileSets,
                Links =
                [
                    new OgcLink
                    {
                        Href = tilesListPath,
                        Rel = "self",
                        Type = MediaTypes.Json,
                        Title = "This tileset list"
                    },
                    new OgcLink
                    {
                        Href = BuildPath(basePathPrefix, $"/ogc/maps/collections/{collectionId}/map"),
                        Rel = "parent",
                        Type = MediaTypes.Png,
                        Title = "Collection map"
                    }
                ]
            };

            OgcMapsLog.TileSetsRetrieved(_logger, layerId, response.Tilesets.Length);
            scope.SetSuccess(response.Tilesets.Length);

            return Results.Ok(response);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OgcMapsLog.TileSetRetrievalFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return CreateErrorResult(context, "An error occurred while retrieving map tile sets.");
        }
    }

    public async Task<IResult> GetMapTileSetAsync(
        RequestedMapCollection requested,
        string tileMatrixSetId,
        HttpContext? context = null,
        CancellationToken cancellationToken = default)
    {
        var layerId = requested.LayerId;
        using var scope = HonuaTelemetryScope.StartFeature(
            "metadata",
            HonuaTelemetry.Protocols.OgcMaps,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "get-map-tile-set")
             .WithTag("honua.tile_matrix_set_id", tileMatrixSetId);

        try
        {
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var (collection, accessError) = await OgcMapsResourceResolver.ResolveAuthorizedCollectionAsync(
                snapshot, (requested, context, _logger), cancellationToken).ConfigureAwait(false);
            if (accessError is not null)
            {
                return accessError;
            }
            var (resource, service) = collection!;
            var collectionId = CollectionIdOf(snapshot, requested);

            var basePathPrefix = ResolveBasePathPrefix(context);
            var tileMatrixSetBasePath = BuildPath(basePathPrefix, "/ogc/tiles/tileMatrixSets");
            var includeOgcTilesLinks = IsOgcApiTilesEnabled(service, collection.Source?.Publication);
            var tileSet = BuildTileSets((layerId, collectionId), resource.Metadata.Name, basePathPrefix, tileMatrixSetBasePath, includeOgcTilesLinks)
                .FirstOrDefault(candidate => string.Equals(
                    candidate.TileMatrixSetId,
                    tileMatrixSetId,
                    StringComparison.OrdinalIgnoreCase));

            if (tileSet == null)
            {
                return CreateNotFoundResult(context, $"Tile matrix set '{tileMatrixSetId}' not found");
            }

            scope.SetSuccess(1);
            return Results.Ok(tileSet);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            OgcMapsLog.TileSetRetrievalFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return CreateErrorResult(context, "An error occurred while retrieving map tile set metadata.");
        }
    }

    private static IResult CreateNotFoundResult(HttpContext? context, string message)
        => context is not null
            ? StandardErrorHelpers.CreateNotFound(context, message)
            : Results.NotFound();

    private static IResult CreateErrorResult(HttpContext? context, string message)
        => context is not null
            ? StandardErrorHelpers.CreateInternalServerError(context, message)
            : Results.Problem(message, statusCode: 500);

    // The storage number of the dataset while it leads back to this layer.
    private static string CollectionIdOf(MetadataV2GraphSnapshot snapshot, RequestedMapCollection requested)
        => requested.Source is not { } source || SharedLayerName.ForStorageNumber(snapshot, requested.LayerId).Means(source.Publication)
            ? requested.LayerId.ToString(CultureInfo.InvariantCulture)
            : Uri.EscapeDataString(source.Publication.Metadata.Id);

    private static TileSet[] BuildTileSets(
        (int LayerId, string CollectionId) collection,
        string? layerName,
        string basePathPrefix,
        string tileMatrixSetBasePath,
        bool includeOgcTilesLinks)
    {
        var displayName = string.IsNullOrWhiteSpace(layerName)
            ? $"Layer {collection.LayerId}"
            : layerName;

        return OgcTileMatrixSetDescriptors.Supported
            .Select(descriptor => BuildTileSet(
                collection.CollectionId,
                displayName,
                basePathPrefix,
                tileMatrixSetBasePath,
                descriptor,
                includeOgcTilesLinks))
            .ToArray();
    }

    private static TileSet BuildTileSet(
        string collectionId,
        string displayName,
        string basePathPrefix,
        string tileMatrixSetBasePath,
        OgcTileMatrixSetDescriptor descriptor,
        bool includeOgcTilesLinks)
    {
        var tileSetPath = BuildPath(
            basePathPrefix,
            $"/ogc/maps/collections/{collectionId}/map/tiles/{descriptor.Id}");
        var tileTemplate = BuildPath(
            basePathPrefix,
            $"/ogc/tiles/collections/{collectionId}/tiles/{descriptor.Id}/{{tileMatrix}}/{{tileRow}}/{{tileCol}}?f=png");
        var links = new List<OgcLink>
        {
            new()
            {
                Href = tileSetPath,
                Rel = "self",
                Type = MediaTypes.Json,
                Title = "This tileset"
            }
        };

        if (includeOgcTilesLinks)
        {
            links.Add(new OgcLink
            {
                Href = tileTemplate,
                Rel = "item",
                Type = MediaTypes.Png,
                Title = "PNG map tiles",
                Templated = true
            });
            links.Add(new OgcLink
            {
                Href = $"{tileMatrixSetBasePath}/{descriptor.Id}",
                Rel = "http://www.opengis.net/def/rel/ogc/1.0/tiling-scheme",
                Type = MediaTypes.Json,
                Title = $"{descriptor.ProjectionName} tile matrix set definition"
            });
        }

        return new TileSet
        {
            Title = $"Map tiles for {displayName} in {descriptor.ProjectionName}",
            Description = $"Map tiles generated from {displayName} using {descriptor.ProjectionName} projection",
            Crs = descriptor.Crs,
            TileMatrixSetId = descriptor.Id,
            TileMatrixSetUri = descriptor.Uri,
            Links = [.. links]
        };
    }

    private static string ResolveBasePathPrefix(HttpContext? context)
    {
        return context is null ? string.Empty : BaseUrlResolver.GetBaseUrl(context);
    }

    private static string BuildPath(string basePathPrefix, string relativePath)
        => string.IsNullOrWhiteSpace(basePathPrefix)
            ? relativePath
            : $"{basePathPrefix}{relativePath}";

    private static bool IsOgcApiTilesEnabled(MetadataV2Service? service, MetadataV2Layer? publication)
        => ServiceProtocols.IsProtocolEnabled(service, publication, OgcApiTilesProtocol);

}
