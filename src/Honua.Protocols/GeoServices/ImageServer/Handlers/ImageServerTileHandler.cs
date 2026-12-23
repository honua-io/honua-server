// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Claims;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Tiles;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Protocols.GeoServices;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Infrastructure.Services;
using Honua.ServiceDefaults;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal sealed class ImageServerTileHandler
{
    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IRasterStore _rasterStore;
    private readonly ICogTileResolver? _cogTileResolver;
    private readonly ILogger<ImageServerTileHandler> _logger;

    public ImageServerTileHandler(
        IMetadataV2GraphProvider graphProvider,
        IRasterStore rasterStore,
        ILogger<ImageServerTileHandler> logger,
        ICogTileResolver? cogTileResolver = null)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _rasterStore = rasterStore ?? throw new ArgumentNullException(nameof(rasterStore));
        _cogTileResolver = cogTileResolver;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IResult> GetImageTileAsync(
        HttpContext context,
        int layerId,
        int level,
        int row,
        int col,
        string format,
        string? publicationId = null,
        int? cacheLayerId = null,
        CancellationToken cancellationToken = default)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "tile",
            HonuaTelemetry.Protocols.ImageServer,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "get-image-tile")
             .WithTag(HonuaTelemetry.Tags.TileZ, level)
             .WithTag(HonuaTelemetry.Tags.TileY, row)
             .WithTag(HonuaTelemetry.Tags.TileX, col);

        try
        {
            // Validate layer exists in the Metadata v2 graph
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var resolved = publicationId is null
                ? ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context)
                : ImageServerV2Lookups.FindByPublicationId(snapshot, publicationId, context);
            if (resolved is null)
            {
                ImageServerLog.LayerNotFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
            }

            try
            {
                WebMercatorTileCoordinates.Validate(level, row, col);
            }
            catch (ArgumentOutOfRangeException)
            {
                // lgtm[cs/user-controlled-bypass]
                // This branch validates public tile coordinates only. ImageServerEndpoints enforces
                // resource access before invoking the handler; coordinate values cannot bypass it.
                return StandardErrorHelpers.CreateBadRequest(context, "Invalid tile coordinates");
            }

            if (!RasterParsingHelpers.TryParseRasterFormat(format, out var rasterFormat))
            {
                return StandardErrorHelpers.CreateBadRequest(context, "Unsupported tile format. Supported formats: png, jpg, jpeg, tiff, tif, cog.");
            }

            if (!ImageServerMosaicHelpers.TryParseTime(context.Request.Query["time"], out var timestamp, out var timeStart, out var timeError))
            {
                return StandardErrorHelpers.CreateBadRequest(context, timeError ?? "Invalid time parameter.");
            }

            var editionError = ImageServerMosaicHelpers.RequireTemporalMosaicAccess(context, timestamp, timeStart);
            if (editionError != null)
            {
                return editionError;
            }

            var resolvedLayer = resolved.Value;
            if (!HasExpectedPublicationBinding(snapshot, resolvedLayer.Publication, layerId, cacheLayerId, publicationId))
            {
                ImageServerLog.LayerNotFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
            }

            if (publicationId is not null && await RequireCurrentPublicationAccessAsync(snapshot, resolvedLayer, context, cancellationToken).ConfigureAwait(false) is { } accessError)
            {
                return accessError;
            }

            var rawMosaicRule = context.Request.Query["mosaicRule"].ToString();
            _ = ImageServerMosaicRule.TryParse(rawMosaicRule, out var parsedMosaicRule, out _, out _);
            if (await ImageServerCatalogSecurity.ValidateMosaicAndTimeAsync(
                    context,
                    resolvedLayer.Resource,
                    (timestamp, timeStart, parsedMosaicRule),
                    "Tile request references a masked catalog field.",
                    cancellationToken).ConfigureAwait(false) is { } maskError)
            {
                return maskError;
            }

            var tileCacheLayerId = resolvedLayer.Publication.LayerIndex ?? layerId;
            var mergeStrategy = ImageServerV2Lookups.ResolveMergeStrategy(
                resolvedLayer.Resource,
                rawMosaicRule);

            var tileGeometry = ImageServerMosaicHelpers.CreateTileEnvelope(level, row, col);
            var selectedRasters = await _rasterStore.QueryRastersAsync(
                layerId,
                new RasterSelectionQuery
                {
                    Geometry = tileGeometry,
                    GeometrySrid = 3857,
                    Timestamp = timestamp,
                    TimeStart = timeStart
                },
                cancellationToken);

            ImageServerLog.ImageTileRequested(_logger, layerId, level, row, col);

            if (selectedRasters.Length == 0 && _cogTileResolver == null)
            {
                ImageServerLog.NoRastersFound(_logger, layerId);
                return CreateMissingTileResponse(context, "No rasters found for layer.");
            }

            if (selectedRasters.Length > 0)
            {
                var storage = context.RequestServices.GetService<ICloudFileStorage>();
                var storageOptions = context.RequestServices.GetService<IOptions<CloudStorageOptions>>()?.Value;
                var tileCacheKey = ImageServerTileCacheKey.Build(
                    storageOptions,
                    snapshot.Etag,
                    resolvedLayer.Publication.Metadata.Id,
                    tileCacheLayerId,
                    TileMatrixSetRegistry.WebMercatorQuadId,
                    DefaultStyleId,
                    ResolveTenantAuthKey(context),
                    selectedRasters,
                    mergeStrategy,
                    timestamp,
                    timeStart,
                    context.Request.Query["mosaicRule"].ToString(),
                    rasterFormat,
                    level,
                    row,
                    col);

                if (await GeoServicesCloudTileCache.TryReadAsync(
                        storage,
                        storageOptions,
                        tileCacheKey,
                        cancellationToken).ConfigureAwait(false) is { } cachedTile)
                {
                    ImageServerLog.ImageTileGenerated(_logger, layerId, cachedTile.Data.Length);
                    scope.SetSuccess(1);
                    return Results.File(cachedTile.Data, cachedTile.ContentType, enableRangeProcessing: true);
                }

                var (tileAdmissionLease, tileAdmissionError) = TryAdmitTile(context, selectedRasters.Length);
                if (tileAdmissionError is not null)
                {
                    return tileAdmissionError;
                }

                using var tileAdmissionScope = tileAdmissionLease;
                var (heavyLease, heavyError) = await HeavyWorkAdmissionHttpResults
                    .TryAcquireAsync(context, "imageserver.tile", cancellationToken)
                    .ConfigureAwait(false);
                if (heavyError is not null)
                {
                    return heavyError;
                }

                using var heavyScope = heavyLease;

                // Get the image tile from PostGIS
                var tileResult = selectedRasters.Length == 1
                    ? await _rasterStore.GetImageTileAsync(
                        layerId,
                        selectedRasters[0].Id,
                        level,
                        row,
                        col,
                        rasterFormat,
                        cancellationToken)
                    : await _rasterStore.GetMosaicImageTileAsync(
                        layerId,
                        selectedRasters.Select(r => r.Id).ToArray(),
                        mergeStrategy,
                        level,
                        row,
                        col,
                        rasterFormat,
                        cancellationToken);

                if (tileResult != null)
                {
                    var result = tileResult.Value;
                    ImageServerLog.ImageTileGenerated(_logger, layerId, result.Data.Length);
                    scope.SetSuccess(1);
                    await GeoServicesCloudTileCache.TryWriteAsync(
                        storage,
                        storageOptions,
                        tileCacheKey,
                        result.Data,
                        result.ContentType,
                        $"{level.ToString(CultureInfo.InvariantCulture)}-{col.ToString(CultureInfo.InvariantCulture)}-{row.ToString(CultureInfo.InvariantCulture)}.{ImageServerTileCacheKey.GetTileFileExtension(rasterFormat)}",
                        ImmutableDictionary<string, string>.Empty
                            .Add("operation", "tile")
                            .Add("protocol", "ImageServer")
                            .Add("layerId", layerId.ToString(CultureInfo.InvariantCulture))
                            .Add("tileMatrixSetId", TileMatrixSetRegistry.WebMercatorQuadId)
                            .Add("z", level.ToString(CultureInfo.InvariantCulture))
                            .Add("x", col.ToString(CultureInfo.InvariantCulture))
                            .Add("y", row.ToString(CultureInfo.InvariantCulture))
                            .Add("format", rasterFormat.ToString())
                            .Add("metadataEtag", snapshot.Etag),
                        cancellationToken).ConfigureAwait(false);
                    return Results.File(result.Data, result.ContentType, enableRangeProcessing: true);
                }
            }

            var cogTile = await TryServeCogTileAsync(
                (context, scope),
                (snapshot, resolvedLayer.Publication),
                new CogLayerTileRequest { LayerId = layerId, Level = level, Row = row, Col = col, Format = rasterFormat },
                cancellationToken).ConfigureAwait(false);
            if (cogTile is not null)
            {
                return cogTile;
            }

            ImageServerLog.ImageTileNotFound(_logger, layerId, level, row, col);
            return CreateMissingTileResponse(context, "Image tile not found.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImageServerLog.ImageTileFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "An error occurred while retrieving the image tile.");
        }
    }

    public async Task<IResult> GetGridImageTileAsync(
        HttpContext context,
        int layerId,
        GridGeometry grid,
        int level,
        int row,
        int col,
        string format,
        string? publicationId = null,
        int? cacheLayerId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(grid);

        using var scope = HonuaTelemetryScope.StartFeature(
            "tile",
            HonuaTelemetry.Protocols.ImageServer,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "get-image-tile")
             .WithTag("honua.tile.matrix_set", grid.Id)
             .WithTag(HonuaTelemetry.Tags.TileZ, level)
             .WithTag(HonuaTelemetry.Tags.TileY, row)
             .WithTag(HonuaTelemetry.Tags.TileX, col);

        try
        {
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var resolved = publicationId is null
                ? ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context)
                : ImageServerV2Lookups.FindByPublicationId(snapshot, publicationId, context);
            if (resolved is null)
            {
                ImageServerLog.LayerNotFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
            }

            if (grid.GetTileBounds(col, row, level) is not { } bounds)
            {
                return StandardErrorHelpers.CreateBadRequest(context, "Invalid tile coordinates");
            }

            if (!RasterParsingHelpers.TryParseRasterFormat(format, out var rasterFormat))
            {
                return StandardErrorHelpers.CreateBadRequest(context, "Unsupported tile format. Supported formats: png, jpg, jpeg, tiff, tif, cog.");
            }

            if (!ImageServerMosaicHelpers.TryParseTime(context.Request.Query["time"], out var timestamp, out var timeStart, out var timeError))
            {
                return StandardErrorHelpers.CreateBadRequest(context, timeError ?? "Invalid time parameter.");
            }

            var editionError = ImageServerMosaicHelpers.RequireTemporalMosaicAccess(context, timestamp, timeStart);
            if (editionError != null)
            {
                return editionError;
            }

            var resolvedLayer = resolved.Value;
            if (!HasExpectedPublicationBinding(snapshot, resolvedLayer.Publication, layerId, cacheLayerId, publicationId))
            {
                ImageServerLog.LayerNotFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
            }

            if (publicationId is not null && await RequireCurrentPublicationAccessAsync(snapshot, resolvedLayer, context, cancellationToken).ConfigureAwait(false) is { } accessError)
            {
                return accessError;
            }

            var rawMosaicRule = context.Request.Query["mosaicRule"].ToString();
            _ = ImageServerMosaicRule.TryParse(rawMosaicRule, out var parsedMosaicRule, out _, out _);
            if (await ImageServerCatalogSecurity.ValidateMosaicAndTimeAsync(
                    context,
                    resolvedLayer.Resource,
                    (timestamp, timeStart, parsedMosaicRule),
                    "Tile request references a masked catalog field.",
                    cancellationToken).ConfigureAwait(false) is { } maskError)
            {
                return maskError;
            }

            var tileCacheLayerId = resolvedLayer.Publication.LayerIndex ?? layerId;
            var mergeStrategy = ImageServerV2Lookups.ResolveMergeStrategy(
                resolvedLayer.Resource,
                rawMosaicRule);

            var tileGeometry = ImageServerMosaicHelpers.CreateEnvelopeGeometry(
                bounds.XMin, bounds.YMin, bounds.XMax, bounds.YMax);
            var selectedRasters = await _rasterStore.QueryRastersAsync(
                layerId,
                new RasterSelectionQuery
                {
                    Geometry = tileGeometry,
                    GeometrySrid = grid.Srid,
                    Timestamp = timestamp,
                    TimeStart = timeStart
                },
                cancellationToken);

            ImageServerLog.ImageTileRequested(_logger, layerId, level, row, col);

            if (selectedRasters.Length == 0)
            {
                var cogTile = await TryServeCogTileAsync(
                    (context, scope),
                    (snapshot, resolvedLayer.Publication),
                    new CogLayerTileRequest { LayerId = layerId, TileMatrixSetId = grid.Id, Level = level, Row = row, Col = col, Format = rasterFormat },
                    cancellationToken).ConfigureAwait(false);
                if (cogTile is not null)
                {
                    return cogTile;
                }

                ImageServerLog.NoRastersFound(_logger, layerId);
                return CreateMissingTileResponse(context, "No rasters found for layer.");
            }

            var storage = context.RequestServices.GetService<ICloudFileStorage>();
            var storageOptions = context.RequestServices.GetService<IOptions<CloudStorageOptions>>()?.Value;
            var window = new RasterTileWindow
            {
                MinX = bounds.XMin,
                MinY = bounds.YMin,
                MaxX = bounds.XMax,
                MaxY = bounds.YMax,
                Srid = grid.Srid,
                TileWidth = grid.TileWidth,
                TileHeight = grid.TileHeight
            };
            var tileCacheKey = ImageServerTileCacheKey.Build(
                storageOptions,
                snapshot.Etag,
                resolvedLayer.Publication.Metadata.Id,
                tileCacheLayerId,
                grid.Id,
                DefaultStyleId,
                ResolveTenantAuthKey(context),
                selectedRasters,
                mergeStrategy,
                timestamp,
                timeStart,
                context.Request.Query["mosaicRule"].ToString(),
                rasterFormat,
                level,
                row,
                col,
                window);

            if (await GeoServicesCloudTileCache.TryReadAsync(
                    storage,
                    storageOptions,
                    tileCacheKey,
                    cancellationToken).ConfigureAwait(false) is { } cachedTile)
            {
                ImageServerLog.ImageTileGenerated(_logger, layerId, cachedTile.Data.Length);
                scope.SetSuccess(1);
                return Results.File(cachedTile.Data, cachedTile.ContentType, enableRangeProcessing: true);
            }

            var (tileAdmissionLease, tileAdmissionError) = TryAdmitTile(context, selectedRasters.Length);
            if (tileAdmissionError is not null)
            {
                return tileAdmissionError;
            }

            using var tileAdmissionScope = tileAdmissionLease;
            var (heavyLease, heavyError) = await HeavyWorkAdmissionHttpResults
                .TryAcquireAsync(context, "imageserver.tile", cancellationToken)
                .ConfigureAwait(false);
            if (heavyError is not null)
            {
                return heavyError;
            }

            using var heavyScope = heavyLease;

            var tileResult = selectedRasters.Length == 1
                ? await _rasterStore.GetImageTileAsync(
                    layerId,
                    selectedRasters[0].Id,
                    window,
                    rasterFormat,
                    cancellationToken)
                : await _rasterStore.GetMosaicImageTileAsync(
                    layerId,
                    selectedRasters.Select(r => r.Id).ToArray(),
                    mergeStrategy,
                    window,
                    rasterFormat,
                    cancellationToken);

            if (tileResult == null)
            {
                ImageServerLog.ImageTileNotFound(_logger, layerId, level, row, col);
                return CreateMissingTileResponse(context, "Image tile not found.");
            }

            var result = tileResult.Value;
            ImageServerLog.ImageTileGenerated(_logger, layerId, result.Data.Length);
            scope.SetSuccess(1);
            await GeoServicesCloudTileCache.TryWriteAsync(
                storage,
                storageOptions,
                tileCacheKey,
                result.Data,
                result.ContentType,
                $"{level.ToString(CultureInfo.InvariantCulture)}-{col.ToString(CultureInfo.InvariantCulture)}-{row.ToString(CultureInfo.InvariantCulture)}.{ImageServerTileCacheKey.GetTileFileExtension(rasterFormat)}",
                ImmutableDictionary<string, string>.Empty
                    .Add("operation", "tile")
                    .Add("protocol", "ImageServer")
                    .Add("layerId", layerId.ToString(CultureInfo.InvariantCulture))
                    .Add("tileMatrixSetId", grid.Id)
                    .Add("z", level.ToString(CultureInfo.InvariantCulture))
                    .Add("x", col.ToString(CultureInfo.InvariantCulture))
                    .Add("y", row.ToString(CultureInfo.InvariantCulture))
                    .Add("format", rasterFormat.ToString())
                    .Add("metadataEtag", snapshot.Etag),
                cancellationToken).ConfigureAwait(false);
            return Results.File(result.Data, result.ContentType, enableRangeProcessing: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImageServerLog.ImageTileFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "An error occurred while retrieving the image tile.");
        }
    }

    // Null when no registered COG covers the tile. The request's layer id is replaced by the storage
    // layer the publication is bound to, which is what COG registrations are keyed by.
    private async Task<IResult?> TryServeCogTileAsync(
        (HttpContext Context, HonuaTelemetryScope Scope) request,
        (MetadataV2GraphSnapshot Snapshot, MetadataV2Layer Publication) layer,
        CogLayerTileRequest tile,
        CancellationToken cancellationToken)
    {
        if (_cogTileResolver is null
            || layer.Snapshot.ResolveStorageLayerId(layer.Publication) is not { } storageLayerId
            || CogPublicationBinding.Resolve(layer.Snapshot, storageLayerId)?.Metadata.Id != layer.Publication.Metadata.Id)
        {
            return null;
        }

        var (heavyLease, heavyError) = await HeavyWorkAdmissionHttpResults
            .TryAcquireAsync(request.Context, "imageserver.tile", cancellationToken)
            .ConfigureAwait(false);
        if (heavyError is not null)
        {
            return heavyError;
        }

        using var heavyScope = heavyLease;
        var lookup = await _cogTileResolver
            .GetTileForLayerAsync(tile with { LayerId = storageLayerId }, cancellationToken)
            .ConfigureAwait(false);
        if (lookup.EditionGateHit)
        {
            request.Scope.WithTag("edition.gated", "true");
            return ImageServerCogRasters.PaymentRequired(request.Context);
        }

        if (lookup.Result is not { } result)
        {
            return CogTileRefusalHttpResults.TryCreate(request.Context, lookup);
        }

        ImageServerLog.ImageTileGenerated(_logger, tile.LayerId, result.Data.Length);
        request.Scope.SetSuccess(1);
        return Results.File(result.Data, result.ContentType, enableRangeProcessing: true);
    }

    private static bool HasExpectedPublicationBinding(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        int expectedStorageLayerId,
        int? expectedCacheLayerId,
        string? expectedPublicationId)
    {
        if (expectedPublicationId is null)
        {
            return true;
        }

        var currentStorageLayerId = snapshot.ResolveStorageLayerId(publication);
        var currentCacheLayerId = publication.LayerIndex ?? currentStorageLayerId;
        return currentStorageLayerId == expectedStorageLayerId
            && currentCacheLayerId == (expectedCacheLayerId ?? expectedStorageLayerId);
    }

    private static async Task<IResult?> RequireCurrentPublicationAccessAsync(
        MetadataV2GraphSnapshot snapshot,
        ImageServerV2Lookups.ResolvedImageLayer resolvedLayer,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (resolvedLayer.Resource is null ||
            !snapshot.Index.ServicesById.TryGetValue(resolvedLayer.Publication.ServiceId, out var service))
        {
            return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
        }

        // Re-run the resolver's protocol gate against the current snapshot as well. Metadata can
        // disable ImageServer for the owning service between endpoint resolution and this second
        // snapshot read without changing the publication or layer bindings, and an in-flight
        // request must not keep rendering tiles for a service that no longer exposes ImageServer.
        if (!MetadataV2ServiceProtocols.IsProtocolEnabled(service, MetadataV2ServiceProtocols.ImageServer))
        {
            return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
        }

        // Authorize the same operation the tile and WMTS routes resolved this publication with
        // (ImageServerLayerResolver defaults to Query), so both checks admit the same principals.
        return await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resolvedLayer.Resource, AuthorizationOperation.Query, service, cancellationToken).ConfigureAwait(false);
    }

    // Once the service advertises a tile cache (TileMetadata:Enabled), its REST tile route serves only the
    // levels that tileInfo lists (0..MaxLevel). A dynamic service advertises no levels and keeps the full
    // grid. WMTS shares the renderer but advertises its own tile matrix set, so it skips this check.
    internal static IResult? RefuseLevelOutsideTileInfo(HttpContext context, int level)
    {
        var tileMetadata = context.RequestServices.GetService<IOptions<ImageServerTileMetadataOptions>>()?.Value;
        return tileMetadata is not { Enabled: true } || level <= tileMetadata.MaxLevel
            ? null
            : StandardErrorHelpers.CreateBadRequest(
                context,
                $"Tile level {level.ToString(CultureInfo.InvariantCulture)} is outside the service tiling scheme (0-{tileMetadata.MaxLevel.ToString(CultureInfo.InvariantCulture)}).");
    }

    private static (RasterAdmissionDecision? Lease, IResult? Error) TryAdmitTile(HttpContext context, int sourceCount)
        => RasterAdmissionHttpResults.TryAdmit(
            context,
            RasterWorkEstimators.ForGridRender(new GridRenderWorkInput
            {
                Surface = RasterSurface.ImageServer,
                Operation = "tile",
                Width = 256,
                Height = 256,
                Bands = 4,
                Sources = sourceCount,
                IncludesDatabaseRead = true
            }));

    private static class WebMercatorTileCoordinates
    {
        private const int MaxZoomLevel = 28;

        internal static void Validate(int level, int row, int col)
        {
            if (level < 0 || level > MaxZoomLevel)
            {
                throw new ArgumentOutOfRangeException(nameof(level));
            }

            var matrixWidth = 1 << level;
            if (row < 0 || row >= matrixWidth)
            {
                throw new ArgumentOutOfRangeException(nameof(row));
            }

            if (col < 0 || col >= matrixWidth)
            {
                throw new ArgumentOutOfRangeException(nameof(col));
            }
        }
    }

    private static IResult CreateMissingTileResponse(HttpContext context, string detail)
        // Tile misses are transport 404s, unlike ordinary GeoServices operation errors.
        // There is no configured blank-tile fallback to advertise or synthesize here.
        => StandardErrorResponseFormatter.FormatError(
            context,
            StandardErrorResponse.NotFound(detail),
            new ErrorResponseFormatterOptions { GeoServicesUseHttpStatus = true });

    // ImageServer tiles are only served in the "default" style; kept as a named constant so the
    // cache key partitions by style even though a non-default style cannot currently be requested.
    private const string DefaultStyleId = "default";

    // Derives the tenant/auth discriminator folded into the tile cache key. Tenant context must
    // vary the key even for anonymous requests because a configured default tenant can still scope
    // catalog and raster access. The value is hashed by ImageServerTileCacheKey and is never exposed
    // in the object path.
    internal static string ResolveTenantAuthKey(HttpContext context)
    {
        var tenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId ?? string.Empty;
        var principal = context.User;
        var identity = principal.Identity;
        var principalId = identity?.IsAuthenticated == true
            ? principal.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? principal.FindFirstValue("sub")
                ?? identity.Name
                ?? string.Empty
            : string.Empty;
        var authenticationType = identity?.IsAuthenticated == true
            ? identity.AuthenticationType ?? string.Empty
            : string.Empty;

        return string.Create(
            CultureInfo.InvariantCulture,
            $"tenant:{tenantId.Length}:{tenantId}|auth:{authenticationType.Length}:{authenticationType}|principal:{principalId.Length}:{principalId}");
    }

}
