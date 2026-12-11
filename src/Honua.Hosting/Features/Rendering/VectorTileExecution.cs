// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Exceptions;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.SharedCaching;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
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

        if (tileProvider is IPooledTileProvider pooledProvider)
        {
            return await ExecutePooledAsync(
                pooledProvider,
                new MvtTileRequest { LayerId = storageLayerId, X = tileCol, Y = tileRow, Z = zoomLevel, Query = query.Value, TileOptions = tileOptions, TileLimits = tileLimits, GridGeometry = gridGeometry },
                new TileResponseContext { HttpContext = context, Activity = activity, ServiceId = serviceId, LayerId = layerId, TileMatrixSetId = tileMatrixSetId, CancellationToken = cancellationToken }).ConfigureAwait(false);
        }

        byte[]? tileData;
        try
        {
            tileData = await tileProvider.GetMvtTileAsync(
                storageLayerId,
                tileCol,
                tileRow,
                zoomLevel,
                query.Value,
                tileOptions,
                tileLimits,
                gridGeometry,
                cancellationToken);
        }
        catch (TileSizeLimitExceededException ex)
        {
            return RefuseOversizedTile(
                context, activity, storageLayerId, tileCol, tileRow, zoomLevel, ex.EncodedBytes, tileLimits.MaxTileSize);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (tileData?.LongLength > tileLimits.MaxTileSize)
        {
            return RefuseOversizedTile(
                context, activity, storageLayerId, tileCol, tileRow, zoomLevel, tileData.LongLength, tileLimits.MaxTileSize);
        }

        if (tileData == null || tileData.Length == 0)
        {
            activity?.SetStatus(ActivityStatusCode.Ok);
            activity?.SetTag(HonuaTelemetry.Tags.FeatureCount, 0);
            UseTilesetLifetime(context, tileOptions, serviceId, layerId, storageLayerId, tileMatrixSetId);
            return Results.NoContent();
        }

        activity?.SetStatus(ActivityStatusCode.Ok);
        activity?.SetTag("honua.tile.bytes", tileData.Length);
        UseTilesetLifetime(context, tileOptions, serviceId, layerId, storageLayerId, tileMatrixSetId);
        return Results.Bytes(tileData, MvtContentType);
    }

    // Renders each layer through its own provider and packs the results into one tile under each layer's name. Any
    // refused query or oversized layer refuses the whole tile; layers with no features in the tile are left out.
    // A composed tile runs one query per layer; the cap bounds that fan-out and the parallelism bounds its connection use.
    internal const int MaxComposedLayers = 32;
    private const int ComposedLayerParallelism = 4;

    internal static async Task<IResult> ExecuteComposedAsync(
        HttpContext context,
        IReadOnlyList<ComposedTileLayer> layers,
        int tileCol,
        int tileRow,
        int zoomLevel,
        TileOptions tileOptions,
        TileLimits tileLimits,
        string serviceId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(layers);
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

        var tiles = new byte[]?[layers.Count];
        long encodedBytes = 0;
        var oversizedLayer = -1;
        long oversizedBytes = 0;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void RecordOversized(int index, long bytes)
        {
            if (Interlocked.CompareExchange(ref oversizedLayer, index, -1) == -1)
            {
                oversizedBytes = bytes;
                budget.Cancel();
            }
        }

        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, layers.Count),
                new ParallelOptions { MaxDegreeOfParallelism = ComposedLayerParallelism, CancellationToken = budget.Token },
                async (index, token) =>
                {
                    var layer = layers[index];
                    byte[]? tileData;
                    try
                    {
                        tileData = await layer.Provider.GetMvtTileAsync(
                            layer.StorageLayerId,
                            tileCol,
                            tileRow,
                            zoomLevel,
                            layer.Query.Value,
                            tileOptions,
                            tileLimits,
                            gridGeometry: null,
                            token).ConfigureAwait(false);
                    }
                    catch (TileSizeLimitExceededException ex)
                    {
                        RecordOversized(index, ex.EncodedBytes);
                        return;
                    }

                    if (tileData is not { Length: > 0 })
                    {
                        return;
                    }

                    tiles[index] = tileData;
                    var total = Interlocked.Add(ref encodedBytes, tileData.LongLength);
                    if (total > tileLimits.MaxTileSize)
                    {
                        RecordOversized(index, total);
                    }
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (oversizedLayer >= 0 && !cancellationToken.IsCancellationRequested)
        {
            // The budget was spent; the remaining layers were cancelled rather than rendered.
        }

        if (oversizedLayer >= 0)
        {
            return RefuseOversizedTile(
                context, null, layers[oversizedLayer].StorageLayerId, tileCol, tileRow, zoomLevel, oversizedBytes, tileLimits.MaxTileSize);
        }

        var rendered = new List<NamedMvtTile>(layers.Count);
        for (var index = 0; index < layers.Count; index++)
        {
            if (tiles[index] is { } tile)
            {
                rendered.Add(new NamedMvtTile(layers[index].Name, tile));
            }
        }

        UseTilesetLifetime(context, tileOptions, serviceId, layerId: "*", layers[0].StorageLayerId);
        return rendered.Count == 0
            ? Results.NoContent()
            : Results.Bytes(MvtTileComposer.Compose(rendered), MvtContentType);
    }

    private readonly record struct TileResponseContext
    {
        internal required HttpContext HttpContext { get; init; }
        internal Activity? Activity { get; init; }
        internal string? ServiceId { get; init; }
        internal string? LayerId { get; init; }
        internal string? TileMatrixSetId { get; init; }
        internal CancellationToken CancellationToken { get; init; }
    }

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

        return FinalizePooledTile(tileData, request, response);
    }

    private static IResult FinalizePooledTile(PooledTileData? tileData, MvtTileRequest request, TileResponseContext response)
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

            response.Activity?.SetTag("honua.tile.bytes", tileData.Length);
            if (tileData.EncodingStrategy is { } strategy)
            {
                response.HttpContext.Response.Headers[EncodingStrategyHeader] = strategy;
                response.Activity?.SetTag("honua.tile.strategy", strategy);
            }

            return new PooledTileContentResult(tileData, MvtContentType);
        }
        catch
        {
            tileData?.Dispose();
            throw;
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
internal sealed record ComposedTileLayer(string Name, ITileProvider Provider, int StorageLayerId, VectorTileQuery Query);
