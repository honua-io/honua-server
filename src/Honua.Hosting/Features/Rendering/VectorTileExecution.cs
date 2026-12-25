// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Exceptions;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.SharedCaching;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Core.Queries.Filters;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.Rendering;

internal static partial class VectorTileExecution
{
    private const string MvtContentType = "application/vnd.mapbox-vector-tile";

    internal const string EncodingStrategyHeader = "Honua-Tile-Strategy";

    internal static FeatureQuery CreateQuery(
        int spatialReferenceSrid,
        string? where = null,
        SqlFragment? sqlFilter = null,
        TemporalFilter? temporalFilter = null)
        => new()
        {
            Where = where,
            SqlFilter = sqlFilter,
            SpatialReferenceSrid = spatialReferenceSrid,
            TemporalFilter = temporalFilter
        };

    // Default tile matrix set for tile serve paths that do not carry an explicit
    // matrix set in their route (e.g. the GeoServices /tiles/{layerId} endpoint).
    private const string DefaultTileMatrixSetId = "WebMercatorQuad";

    [RequiresPublishedLayerScope]
    internal static async Task<IResult> ExecuteAsync(
        HttpContext context,
        ITileProvider tileProvider,
        int storageLayerId,
        int tileCol,
        int tileRow,
        int zoomLevel,
        VectorTileQuery query,
        TileOptions tileOptions,
        TileLimits tileLimits,
        CancellationToken cancellationToken,
        Activity? activity = null,
        string? serviceId = null,
        string? layerId = null,
        string? tileMatrixSetId = null,
        GridGeometry? gridGeometry = null)
    {
        if (query.IsRefused)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context, "Invalid query parameters", ["The request references a field that is not available."]);
        }

        var request = new MvtTileRequest
        {
            LayerId = storageLayerId,
            X = tileCol,
            Y = tileRow,
            Z = zoomLevel,
            Query = query.Value,
            TileOptions = tileOptions,
            TileLimits = tileLimits,
            GridGeometry = gridGeometry
        };
        var responseContext = new TileResponseContext
        {
            HttpContext = context,
            Layer = query.Layer,
            Activity = activity,
            ServiceId = serviceId,
            LayerId = layerId,
            TileMatrixSetId = tileMatrixSetId,
            CancellationToken = cancellationToken
        };
        return await ExecuteWithCacheAsync(tileProvider, request, responseContext).ConfigureAwait(false);
    }

    [RequiresPublishedLayerScope]
    private static async Task<IResult> ExecuteWithCacheAsync(
        ITileProvider tileProvider, MvtTileRequest request, TileResponseContext response)
    {
        var cachePlan = await TryPlanMvtCacheAsync(request, response).ConfigureAwait(false);
        if (cachePlan is not null && await MvtTileCache.TryReadAsync(cachePlan, response.CancellationToken).ConfigureAwait(false) is { } hit)
        {
            return CreateCacheHitResult(request, response, hit.Data);
        }

        response = response with { CachePlan = cachePlan };
        if (tileProvider is IPooledTileProvider pooledProvider)
        {
            return await ExecutePooledAsync(pooledProvider, request, response).ConfigureAwait(false);
        }

        byte[]? tileData;
        try
        {
            tileData = await tileProvider.GetMvtTileAsync(
                request.LayerId, request.X, request.Y, request.Z, request.Query,
                request.TileOptions, request.TileLimits, request.GridGeometry, response.CancellationToken);
        }
        catch (TileSizeLimitExceededException ex)
        {
            return RefuseOversizedTile(
                response.HttpContext, response.Activity, request.LayerId, request.X, request.Y, request.Z,
                ex.EncodedBytes, request.TileLimits.MaxTileSize);
        }

        return await FinalizeTileBytesAsync(tileData, request, response).ConfigureAwait(false);
    }

    [RequiresPublishedLayerScope]
    private static Task<MvtTileCachePlan?> TryPlanMvtCacheAsync(MvtTileRequest request, TileResponseContext response)
        => MvtTileCache.TryPlanAsync(
            response.HttpContext,
            new MvtTileCachePlanRequest
            {
                StorageLayerId = request.LayerId,
                ResourceId = response.Layer.Resource.Metadata.Id,
                X = request.X,
                Y = request.Y,
                Z = request.Z,
                Query = request.Query,
                ServiceId = MvtTileCacheAddress.ServiceKey,
                LayerId = MvtTileCacheAddress.LayerKey(
                    request.LayerId, response.Layer.Resource.Metadata.Id, response.Layer.StorageBindingId),
                TileMatrixSetId = response.TileMatrixSetId,
                Style = response.HttpContext.Request.Query["style"].ToString(),
                TileOptions = request.TileOptions
            },
            response.CancellationToken);

    private static IResult CreateCacheHitResult(MvtTileRequest request, TileResponseContext response, byte[] data)
    {
        response.Activity?.SetStatus(ActivityStatusCode.Ok);
        response.Activity?.SetTag("honua.tile.bytes", data.Length);
        response.Activity?.SetTag("honua.tile.cache_hit", true);
        UseTilesetLifetime(response.HttpContext, request.TileOptions, response.ServiceId, response.LayerId, request.LayerId, response.TileMatrixSetId);
        return Results.Bytes(data, MvtContentType);
    }

    private static async Task<IResult> FinalizeTileBytesAsync(
        byte[]? tileData, MvtTileRequest request, TileResponseContext response)
    {
        response.CancellationToken.ThrowIfCancellationRequested();
        if (tileData?.LongLength > request.TileLimits.MaxTileSize)
        {
            return RefuseOversizedTile(
                response.HttpContext, response.Activity, request.LayerId, request.X, request.Y, request.Z,
                tileData.LongLength, request.TileLimits.MaxTileSize);
        }

        if (tileData == null || tileData.Length == 0)
        {
            response.Activity?.SetStatus(ActivityStatusCode.Ok);
            response.Activity?.SetTag(HonuaTelemetry.Tags.FeatureCount, 0);
            UseTilesetLifetime(response.HttpContext, request.TileOptions, response.ServiceId, response.LayerId, request.LayerId, response.TileMatrixSetId);
            return Results.NoContent();
        }

        if (response.CachePlan is { } cachePlan)
        {
            await MvtTileCache.TryWriteAsync(cachePlan, tileData, response.CancellationToken).ConfigureAwait(false);
        }

        response.Activity?.SetStatus(ActivityStatusCode.Ok);
        response.Activity?.SetTag("honua.tile.bytes", tileData.Length);
        UseTilesetLifetime(response.HttpContext, request.TileOptions, response.ServiceId, response.LayerId, request.LayerId, response.TileMatrixSetId);
        return Results.Bytes(tileData, MvtContentType);
    }

    // Renders each layer through its own provider and packs the results into one tile under each layer's name. Any
    // refused query or oversized layer refuses the whole tile; layers with no features in the tile are left out.
    // A composed tile runs one query per layer; the cap bounds that fan-out and the parallelism bounds its connection use.
    internal const int MaxComposedLayers = 32;
    private const int ComposedLayerParallelism = 4;

    internal static async Task<IResult> ExecuteComposedAsync(
        HttpContext context, ComposedTileRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var layers = request.Layers;
        if (layers.Any(static layer => layer.Query.IsRefused))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context, "Invalid query parameters", ["The request references a field that is not available."]);
        }

        if (layers.Count > MaxComposedLayers)
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Too many tile layers",
                [$"A vector tile composes at most {MaxComposedLayers} layers; this service has {layers.Count}."]);
        }

        var rendering = await RenderComposedLayersAsync(request, cancellationToken).ConfigureAwait(false);
        if (rendering.Oversized is { } oversized)
        {
            return RefuseOversizedTile(context, null, layers[oversized.LayerIndex].StorageLayerId, request.TileCol, request.TileRow,
                request.ZoomLevel, oversized.EncodedBytes, request.TileLimits.MaxTileSize);
        }

        UseTilesetLifetime(context, request.TileOptions, request.ServiceId, layerId: "*", layers[0].StorageLayerId);
        var rendered = layers
            .Select((layer, index) => (layer.Name, Tile: rendering.Tiles[index]))
            .Where(static entry => entry.Tile is not null)
            .Select(static entry => new NamedMvtTile(entry.Name, entry.Tile!))
            .ToList();
        return rendered.Count == 0
            ? Results.NoContent()
            : Results.Bytes(MvtTileComposer.Compose(rendered), MvtContentType);
    }

    // Every layer first renders within the whole budget. When the layers together pass it, the largest render once
    // more within an equal share of what the smaller ones leave, so the tile fits as a single-layer tile would.
    private static async Task<ComposedRendering> RenderComposedLayersAsync(
        ComposedTileRequest request, CancellationToken cancellationToken)
    {
        var tiles = new byte[]?[request.Layers.Count];
        var pass = new ComposedPass(tiles, [.. Enumerable.Range(0, tiles.Length)], request.TileLimits);
        var oversized = await RenderPassAsync(request, pass, cancellationToken).ConfigureAwait(false);
        if (oversized is not null || LargestLayerShare(tiles, request.TileLimits.MaxTileSize) is not { } share)
        {
            return new ComposedRendering(tiles, oversized);
        }

        var tooLarge = pass.LayerIndexes.Where(index => tiles[index]?.LongLength > share).ToArray();
        pass = new ComposedPass(tiles, tooLarge, request.TileLimits.WithMaxTileSize(share));
        return new ComposedRendering(tiles, await RenderPassAsync(request, pass, cancellationToken).ConfigureAwait(false));
    }

    // Null when the tiles fit together.
    private static long? LargestLayerShare(byte[]?[] tiles, long budget)
    {
        var sizes = tiles.OfType<byte[]>().Select(static tile => tile.LongLength).Order().ToArray();
        var remaining = budget;
        for (var index = 0; index < sizes.Length; index++)
        {
            var share = remaining / (sizes.Length - index);
            if (sizes[index] > share)
            {
                return share;
            }

            remaining -= sizes[index];
        }

        return null;
    }

    // Layers render a few at a time; one that cannot fit its limit refuses the tile and cancels the rest.
    private static async Task<OversizedLayer?> RenderPassAsync(
        ComposedTileRequest request, ComposedPass pass, CancellationToken cancellationToken)
    {
        OversizedLayer? oversized = null;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            await Parallel.ForEachAsync(
                pass.LayerIndexes,
                new ParallelOptions { MaxDegreeOfParallelism = ComposedLayerParallelism, CancellationToken = cancellation.Token },
                async (index, token) =>
                {
                    var layer = new ComposedLayerRender(request, request.Layers[index], pass.Limits);
                    var (data, oversizedBytes) = await RenderComposedLayerAsync(layer, token).ConfigureAwait(false);
                    pass.Tiles[index] = data;
                    if (oversizedBytes is { } bytes &&
                        Interlocked.CompareExchange(ref oversized, new OversizedLayer(index, bytes), null) is null)
                    {
                        await cancellation.CancelAsync().ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref oversized) is not null && !cancellationToken.IsCancellationRequested)
        {
            // The tile is refused; the remaining layers were cancelled rather than rendered.
        }

        return oversized;
    }

    private sealed record ComposedPass(byte[]?[] Tiles, int[] LayerIndexes, TileLimits Limits);

    private readonly record struct ComposedLayerRender(ComposedTileRequest Request, ComposedTileLayer Layer, TileLimits Limits);

    private static async Task<(byte[]? Data, long? OversizedBytes)> RenderComposedLayerAsync(
        ComposedLayerRender render, CancellationToken cancellationToken)
    {
        var (request, layer, limits) = render;
        try
        {
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(layer.Publication);
            var data = await layer.Provider.GetMvtTileAsync(
                layer.StorageLayerId,
                request.TileCol,
                request.TileRow,
                request.ZoomLevel,
                layer.Query.Value,
                request.TileOptions,
                limits,
                gridGeometry: null,
                cancellationToken).ConfigureAwait(false);
            return data switch
            {
                null or { Length: 0 } => (null, null),
                _ when data.LongLength > limits.MaxTileSize => (null, data.LongLength),
                _ => (data, null)
            };
        }
        catch (TileSizeLimitExceededException ex)
        {
            return (null, ex.EncodedBytes);
        }
    }

    private sealed record OversizedLayer(int LayerIndex, long EncodedBytes);

    private sealed record ComposedRendering(byte[]?[] Tiles, OversizedLayer? Oversized);

    private readonly record struct TileResponseContext
    {
        internal required HttpContext HttpContext { get; init; }
        internal required TileLayerSource Layer { get; init; }
        internal Activity? Activity { get; init; }
        internal string? ServiceId { get; init; }
        internal string? LayerId { get; init; }
        internal string? TileMatrixSetId { get; init; }
        internal MvtTileCachePlan? CachePlan { get; init; }
        internal CancellationToken CancellationToken { get; init; }
    }

    [RequiresPublishedLayerScope]
    private static async Task<IResult> ExecutePooledAsync(
        IPooledTileProvider pooledProvider, MvtTileRequest request, TileResponseContext response)
    {
        PooledTileData? tileData;
        try
        {
            tileData = await pooledProvider.GetMvtTilePooledAsync(request, response.CancellationToken).ConfigureAwait(false);
        }
        catch (TileSizeLimitExceededException ex)
        {
            return RefuseOversizedTile(
                response.HttpContext, response.Activity, request.LayerId, request.X, request.Y, request.Z,
                ex.EncodedBytes, request.TileLimits.MaxTileSize);
        }

        return await FinalizePooledTileAsync(tileData, request, response).ConfigureAwait(false);
    }

    private static async Task<IResult> FinalizePooledTileAsync(PooledTileData? tileData, MvtTileRequest request, TileResponseContext response)
    {
        try
        {
            response.CancellationToken.ThrowIfCancellationRequested();
            if (tileData is { Length: > 0 } && tileData.Length > request.TileLimits.MaxTileSize)
            {
                var encodedBytes = tileData.Length;
                tileData.Dispose();
                return RefuseOversizedTile(
                    response.HttpContext, response.Activity, request.LayerId, request.X, request.Y, request.Z,
                    encodedBytes, request.TileLimits.MaxTileSize);
            }

            response.Activity?.SetStatus(ActivityStatusCode.Ok);
            UseTilesetLifetime(response.HttpContext, request.TileOptions, response.ServiceId, response.LayerId, request.LayerId, response.TileMatrixSetId);
            if (tileData is null || tileData.Length == 0)
            {
                tileData?.Dispose();
                response.Activity?.SetTag(HonuaTelemetry.Tags.FeatureCount, 0);
                return Results.NoContent();
            }

            await WritePooledTileCacheAndTelemetryAsync(tileData, response).ConfigureAwait(false);
            return new PooledTileContentResult(tileData, MvtContentType);
        }
        catch
        {
            tileData?.Dispose();
            throw;
        }
    }

    private static async Task WritePooledTileCacheAndTelemetryAsync(PooledTileData tileData, TileResponseContext response)
    {
        if (response.CachePlan is { } cachePlan)
        {
            await MvtTileCache.TryWriteAsync(cachePlan, tileData.Span.ToArray(), response.CancellationToken).ConfigureAwait(false);
        }

        response.Activity?.SetTag("honua.tile.bytes", tileData.Length);
        if (tileData.EncodingStrategy is { } strategy)
        {
            response.HttpContext.Response.Headers[EncodingStrategyHeader] = strategy;
            response.Activity?.SetTag("honua.tile.strategy", strategy);
        }
    }

    // The over-budget refusal is logged because a cached refusal skips this path, so the line is once per tile per cache lifetime.
    private static IResult RefuseOversizedTile(
        HttpContext context,
        Activity? activity,
        int storageLayerId,
        int tileCol,
        int tileRow,
        int zoomLevel,
        long encodedBytes,
        long maxTileSize)
    {
        activity?.SetStatus(ActivityStatusCode.Error);
        activity?.SetTag("honua.tile.bytes", encodedBytes);

        var logger = context.RequestServices
            .GetService<ILoggerFactory>()?
            .CreateLogger(typeof(VectorTileExecution));
        if (logger is not null)
        {
            LogTileRefusedOverBudget(logger, storageLayerId, zoomLevel, tileCol, tileRow, encodedBytes, maxTileSize);
        }

        return StandardErrorHelpers.CreatePayloadTooLarge(context, new TileSizeLimitExceededException().Message);
    }

    [LoggerMessage(
        EventId = 3473,
        Level = LogLevel.Warning,
        Message = "Refused vector tile {LayerId}/{Zoom}/{TileCol}/{TileRow}: encoded {EncodedBytes} bytes still exceeds Limits:Tiles:MaxTileSize ({MaxTileSize} bytes) after generalization.")]
    private static partial void LogTileRefusedOverBudget(
        ILogger logger,
        int layerId,
        int zoom,
        int tileCol,
        int tileRow,
        long encodedBytes,
        long maxTileSize);

    internal static void UseTilesetLifetime(
        HttpContext context,
        TileOptions tileOptions,
        string? serviceId,
        string? layerId,
        int storageLayerId,
        string? tileMatrixSetId = null)
    {
        var tileset = new TilesetAddress(
            serviceId ?? string.Empty,
            layerId ?? storageLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            tileMatrixSetId ?? DefaultTileMatrixSetId);
        SharedCacheResponse.UseTileset(context, tileOptions, tileset);
    }
}

// One layer of a composed tile: the name it carries in the tile and how to render it.
internal sealed class ComposedTileLayer
{
    internal required string Name { get; init; }

    internal required ITileProvider Provider { get; init; }

    internal required int StorageLayerId { get; init; }

    internal required VectorTileQuery Query { get; init; }

    internal MetadataV2Layer? Publication { get; init; }
}

internal sealed class ComposedTileRequest
{
    internal required IReadOnlyList<ComposedTileLayer> Layers { get; init; }

    internal required int TileCol { get; init; }

    internal required int TileRow { get; init; }

    internal required int ZoomLevel { get; init; }

    internal required TileOptions TileOptions { get; init; }

    internal required TileLimits TileLimits { get; init; }

    internal required string ServiceId { get; init; }
}
