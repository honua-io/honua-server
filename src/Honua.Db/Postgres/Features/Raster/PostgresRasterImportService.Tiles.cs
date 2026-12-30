// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterImportService
{
    private const int TileBatchSize = 32;
    private const int MaxPreGeneratedTiles = 128;
    private static readonly TimeSpan TileBatchTimeout = TimeSpan.FromSeconds(120);
    private static readonly int TileBatchTimeoutSeconds = TransactionStatementBudget.CommandTimeoutSeconds(TileBatchTimeout);

    private enum ZoomSkipReason { None, ExceededCap, OutOfRange }

    private readonly record struct TileEnvelopePart
    {
        public required double XMin { get; init; }
        public required double YMin { get; init; }
        public required double XMax { get; init; }
        public required double YMax { get; init; }
    }

    private readonly record struct TileBounds
    {
        public static TileBounds Empty => new() { MinX = 1, MaxX = 0, MinY = 1, MaxY = 0 };
        public required long MinX { get; init; }
        public required long MaxX { get; init; }
        public required long MinY { get; init; }
        public required long MaxY { get; init; }
    }

    private readonly record struct ZoomLevelOutcome(int Inserted, ZoomSkipReason SkipReason);
    private readonly record struct TileInsertClause(string BatchJoin, string WindowFilter, IReadOnlyList<StretchBounds>? StretchBounds);
    private readonly record struct TileProgressUpdate(int Zoom, int TotalTiles, int InsertedInZoom);

    private sealed class TileGenerationRequest
    {
        public required DbConnection Connection { get; init; }
        public required DbTransaction Transaction { get; init; }
        public required long RasterId { get; init; }
        public required int SourceSrid { get; init; }
        public required int[] ZoomLevels { get; init; }
        public IProgress<RasterImportProgress>? Progress { get; init; }
        public required string OperationId { get; init; }
        public required DateTimeOffset StartedAt { get; init; }
        public required List<string> Warnings { get; init; }
    }

    private readonly record struct ZoomLevelWork
    {
        public required int Zoom { get; init; }
        public required List<TileEnvelopePart> EnvelopeParts { get; init; }
        public required IReadOnlyList<StretchBounds>? StretchBounds { get; init; }
        public required int TotalTiles { get; init; }
    }

    private readonly record struct ZoomBatchWork(int Zoom, List<(int X, int Y)> Tiles, IReadOnlyList<StretchBounds>? StretchBounds);

    private async Task<int> GenerateAndStoreTilesAsync(TileGenerationRequest request, CancellationToken cancellationToken)
    {
        var statistics = await LoadBandStatisticsAsync(request, cancellationToken).ConfigureAwait(false);
        var stretchBounds = DefaultDisplayStretch.Resolve([.. statistics]);
        await RasterTileExecution.DisableJitAsync(request.Connection, request.Transaction, cancellationToken).ConfigureAwait(false);
        var previousTimeoutMs = await RaiseTileGenerationTimeoutAsync(request, cancellationToken).ConfigureAwait(false);
        var envelopeParts = await LoadMercatorEnvelopePartsAsync(request, cancellationToken).ConfigureAwait(false);

        var totalTiles = 0;
        var capSkippedZooms = new List<int>();
        var outOfRangeZooms = new List<int>();
        foreach (var zoom in request.ZoomLevels.Distinct().Order())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var work = new ZoomLevelWork { Zoom = zoom, EnvelopeParts = envelopeParts, StretchBounds = stretchBounds, TotalTiles = totalTiles };
            var outcome = await ProcessZoomLevelAsync(request, work, cancellationToken).ConfigureAwait(false);
            totalTiles += outcome.Inserted;
            if (outcome.SkipReason == ZoomSkipReason.ExceededCap) capSkippedZooms.Add(zoom);
            else if (outcome.SkipReason == ZoomSkipReason.OutOfRange) outOfRangeZooms.Add(zoom);
        }

        if (previousTimeoutMs is { } restoreMs)
        {
            await SetStatementTimeoutAsync(request, TimeSpan.FromMilliseconds(restoreMs), cancellationToken).ConfigureAwait(false);
        }

        AppendTileGenerationWarnings(request.Warnings, capSkippedZooms, outOfRangeZooms);
        return totalTiles;
    }

    private async Task<List<RasterStatistics>> LoadBandStatisticsAsync(TileGenerationRequest request, CancellationToken cancellationToken)
    {
        var statistics = new List<RasterStatistics>();
        await using var command = request.Connection.CreateCommand();
        command.Transaction = request.Transaction;
#pragma warning disable S2077 // Table name is validated by SchemaSearchPath; value is parameterized.
        command.CommandText = $"""
            SELECT band_number, min_value, max_value FROM {_rasterStatisticsTable}
            WHERE raster_data_id = @rasterId ORDER BY band_number
            """;
#pragma warning restore S2077
        command.AddParameter("@rasterId", request.RasterId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            statistics.Add(new RasterStatistics
            {
                Band = reader.GetInt32(0),
                MinValue = reader.IsDBNull(1) ? null : reader.GetDouble(1),
                MaxValue = reader.IsDBNull(2) ? null : reader.GetDouble(2)
            });
        }

        return statistics;
    }

    private static async Task<long?> RaiseTileGenerationTimeoutAsync(TileGenerationRequest request, CancellationToken cancellationToken)
    {
        await using var readCommand = request.Connection.CreateCommand();
        readCommand.Transaction = request.Transaction;
        readCommand.CommandText = "SELECT setting::bigint FROM pg_settings WHERE name = 'statement_timeout'";
        var currentMs = Convert.ToInt64(
            await readCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);

        if (currentMs == 0 || currentMs >= (long)TileBatchTimeout.TotalMilliseconds)
        {
            return null;
        }

        await SetStatementTimeoutAsync(request, TileBatchTimeout, cancellationToken).ConfigureAwait(false);
        return currentMs;
    }

    private static async Task SetStatementTimeoutAsync(TileGenerationRequest request, TimeSpan budget, CancellationToken cancellationToken)
    {
        await using var command = request.Connection.CreateCommand();
        command.Transaction = request.Transaction;
        command.CommandText = "SELECT set_config('statement_timeout', @limit, true)";
        command.CommandTimeout = TileBatchTimeoutSeconds;
        command.AddParameter("@limit", TransactionStatementBudget.ToSetting(budget));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<TileEnvelopePart>> LoadMercatorEnvelopePartsAsync(TileGenerationRequest request, CancellationToken cancellationToken)
    {
        var parts = new List<TileEnvelopePart>();
        var skippedNonFinite = false;
        await using var command = request.Connection.CreateCommand();
        command.Transaction = request.Transaction;
        command.CommandTimeout = TileBatchTimeoutSeconds;
        command.CommandText = BuildMercatorEnvelopePartsSql(request.SourceSrid);
        command.AddParameter("@rasterId", request.RasterId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var part = new TileEnvelopePart { XMin = reader.GetDouble(0), YMin = reader.GetDouble(1), XMax = reader.GetDouble(2), YMax = reader.GetDouble(3) };
            if (IsFinite(part)) parts.Add(part);
            else skippedNonFinite = true;
        }

        if (skippedNonFinite)
        {
            request.Warnings.Add(
                "Tile pre-generation skipped a non-finite Web Mercator footprint part; affected tiles will render on demand.");
        }

        return parts;
    }

    private string BuildMercatorEnvelopePartsSql(int sourceSrid)
        => $"""
            SELECT env_parts.xmin, env_parts.ymin, env_parts.xmax, env_parts.ymax
            FROM {_rasterDataTable} r,
                 LATERAL ({RasterGridFrameSql.MercatorEnvelopeParts("r.envelope", sourceSrid)}) AS env_parts
            WHERE r.id = @rasterId
            """;

    private async Task<ZoomLevelOutcome> ProcessZoomLevelAsync(TileGenerationRequest request, ZoomLevelWork work, CancellationToken cancellationToken)
    {
        if (work.Zoom is < 0 or > TileMath.MaxSupportedZoomLevel) return new ZoomLevelOutcome(0, ZoomSkipReason.OutOfRange);
        if (work.Zoom == 0) return await ProcessZoomZeroAsync(request, work, cancellationToken).ConfigureAwait(false);

        var remainingBudget = Math.Max(0, MaxPreGeneratedTiles - work.TotalTiles);
        var tiles = CollectBoundedZoomTiles(work.Zoom, work.EnvelopeParts, remainingBudget);
        if (tiles is null) return new ZoomLevelOutcome(0, ZoomSkipReason.ExceededCap);
        if (tiles.Count == 0) return new ZoomLevelOutcome(0, ZoomSkipReason.None);

        var inserted = await InsertZoomTileBatchesAsync(
            request, new ZoomBatchWork(work.Zoom, tiles, work.StretchBounds), cancellationToken).ConfigureAwait(false);
        ReportTileProgress(request, new TileProgressUpdate(work.Zoom, work.TotalTiles + inserted, inserted));
        return new ZoomLevelOutcome(inserted, ZoomSkipReason.None);
    }

    private async Task<ZoomLevelOutcome> ProcessZoomZeroAsync(TileGenerationRequest request, ZoomLevelWork work, CancellationToken cancellationToken)
    {
        if (work.TotalTiles >= MaxPreGeneratedTiles) return new ZoomLevelOutcome(0, ZoomSkipReason.ExceededCap);

        await using var command = request.Connection.CreateCommand();
        command.Transaction = request.Transaction;
        command.CommandTimeout = TileBatchTimeoutSeconds;
        command.CommandText = BuildTileInsertSql(
            "0, 0, 0",
            "ST_TileEnvelope(0, 0, 0)",
            new TileInsertClause(string.Empty, string.Empty, work.StretchBounds));
        command.AddParameter("@rasterId", request.RasterId);
        command.AddParameter("@rendererVersion", RasterCorrectedNearestSql.RendererVersion);
        var inserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        ReportTileProgress(request, new TileProgressUpdate(0, work.TotalTiles + inserted, inserted));
        return new ZoomLevelOutcome(inserted, ZoomSkipReason.None);
    }

    private async Task<int> InsertZoomTileBatchesAsync(TileGenerationRequest request, ZoomBatchWork work, CancellationToken cancellationToken)
    {
        var commandText = BuildTileInsertSql(
            "@zoom, t.x, t.y",
            "ST_TileEnvelope(@zoom, t.x, t.y)",
            new TileInsertClause(
                "CROSS JOIN unnest(@tileXs::integer[], @tileYs::integer[]) AS t(x, y)",
                $"AND {RasterBlockSql.MeetsWindow("r", "ST_TileEnvelope(@zoom, t.x, t.y)")}",
                work.StretchBounds));
        var inserted = 0;
        for (var offset = 0; offset < work.Tiles.Count; offset += TileBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (tileXs, tileYs) = SliceTileBatch(work.Tiles, offset);
            await using var command = request.Connection.CreateCommand();
            command.Transaction = request.Transaction;
            command.CommandTimeout = TileBatchTimeoutSeconds;
            command.CommandText = commandText;
            command.AddParameter("@rasterId", request.RasterId);
            command.AddParameter("@zoom", work.Zoom);
            command.AddParameter("@tileXs", tileXs);
            command.AddParameter("@tileYs", tileYs);
            command.AddParameter("@rendererVersion", RasterCorrectedNearestSql.RendererVersion);
            inserted += await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return inserted;
    }

    private static (int[] TileXs, int[] TileYs) SliceTileBatch(List<(int X, int Y)> tiles, int offset)
    {
        var count = Math.Min(TileBatchSize, tiles.Count - offset);
        var tileXs = new int[count];
        var tileYs = new int[count];
        for (var i = 0; i < count; i++) (tileXs[i], tileYs[i]) = tiles[offset + i];
        return (tileXs, tileYs);
    }

    private string BuildTileInsertSql(string tileCoordsSelect, string envelope, TileInsertClause clause)
    {
        var grid = $"""
            ST_MakeEmptyRaster(256, 256,
                ST_XMin({envelope}), ST_YMax({envelope}),
                (ST_XMax({envelope}) - ST_XMin({envelope})) / 256.0,
                -((ST_YMax({envelope}) - ST_YMin({envelope})) / 256.0),
                0.0, 0.0, 3857)
            """;
        var pixels = _blocks.RequestWindow("r", envelope, new RasterOutputSize(256, 256));
        var framedRaster = RasterCorrectedNearestSql.SampleOverRaster("tile_source.pixels", grid, "r.convex_hull");
        var displayRaster = PostgresRasterStore.BuildTileDisplayRasterExpression(
            framedRaster, grid, RasterFormat.PNG, clause.StretchBounds,
            RecordedAlphaSql.For(_rasterDataTable, "id = @rasterId"));
        var encodedTile = $"(SELECT ST_AsGDALRaster({displayRaster}, 'PNG') AS tile_data OFFSET 0)";
        return $"""
            INSERT INTO {_rasterTilesTable} (raster_data_id, zoom_level, tile_x, tile_y, tile_data, content_type,
                renderer_version, renderer_payload_sha256)
            SELECT @rasterId, {tileCoordsSelect},
                encoded.tile_data, 'image/png', @rendererVersion, sha256(encoded.tile_data)
            FROM {_rasterDataTable} r
            {clause.BatchJoin}
            CROSS JOIN LATERAL (SELECT {pixels} AS pixels) AS tile_source
            CROSS JOIN LATERAL {encodedTile} encoded
            WHERE r.id = @rasterId
              {clause.WindowFilter}
              AND encoded.tile_data IS NOT NULL
            ON CONFLICT (raster_data_id, zoom_level, tile_x, tile_y) DO UPDATE SET
                tile_data = EXCLUDED.tile_data,
                renderer_version = EXCLUDED.renderer_version,
                renderer_payload_sha256 = EXCLUDED.renderer_payload_sha256,
                created_at = NOW()
            """;
    }

    private static List<(int X, int Y)>? CollectBoundedZoomTiles(int zoom, List<TileEnvelopePart> parts, int remainingBudget)
    {
        var tiles = new HashSet<(int X, int Y)>();
        foreach (var part in parts)
        {
            if (!TryAppendPartTiles(tiles, ComputeTileBounds(zoom, part), remainingBudget)) return null;
        }

        var ordered = tiles.ToList();
        ordered.Sort();
        return ordered;
    }

    private static TileBounds ComputeTileBounds(int zoom, TileEnvelopePart part)
    {
        if (!IsFinite(part)) return TileBounds.Empty;
        var tileCountPerAxis = 1L << zoom;
        var halfAxis = 1L << (zoom - 1);
        var tileSize = PostgresRasterStore.WebMercatorWorldSpanMeters / tileCountPerAxis;
        return new TileBounds
        {
            MinX = Math.Max(0L, (long)Math.Floor(part.XMin / tileSize) + halfAxis),
            MaxX = Math.Min(tileCountPerAxis - 1, (long)Math.Floor(part.XMax / tileSize) + halfAxis),
            MinY = Math.Max(0L, halfAxis - (long)Math.Floor(part.YMax / tileSize) - 1),
            MaxY = Math.Min(tileCountPerAxis - 1, halfAxis - (long)Math.Floor(part.YMin / tileSize))
        };
    }

    private static bool IsFinite(TileEnvelopePart part)
        => double.IsFinite(part.XMin) && double.IsFinite(part.YMin)
            && double.IsFinite(part.XMax) && double.IsFinite(part.YMax);

    private static bool TryAppendPartTiles(HashSet<(int X, int Y)> tiles, TileBounds bounds, int cap)
    {
        if (bounds.MinX > bounds.MaxX || bounds.MinY > bounds.MaxY) return true;
        var width = bounds.MaxX - bounds.MinX + 1;
        var height = bounds.MaxY - bounds.MinY + 1;
        if (width > cap || height > cap || width * height > cap) return false;

        for (var x = (int)bounds.MinX; x <= (int)bounds.MaxX; x++)
        {
            for (var y = (int)bounds.MinY; y <= (int)bounds.MaxY; y++) tiles.Add((x, y));
        }

        return tiles.Count <= cap;
    }

    private static void AppendTileGenerationWarnings(List<string> warnings, List<int> capSkippedZooms, List<int> outOfRangeZooms)
    {
        if (capSkippedZooms.Count > 0)
        {
            var zoomList = string.Join(", ", capSkippedZooms.Select(static z => z.ToString(CultureInfo.InvariantCulture)));
            warnings.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Tile pre-generation skipped for zoom level(s) {zoomList} because candidate tile counts exceed the import limit ({MaxPreGeneratedTiles} tiles per import); skipped zoom levels will render on demand."));
        }

        if (outOfRangeZooms.Count > 0)
        {
            var zoomList = string.Join(", ", outOfRangeZooms.Select(static z => z.ToString(CultureInfo.InvariantCulture)));
            warnings.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Tile pre-generation skipped for out-of-range zoom level(s) {zoomList} (supported range: 0-{TileMath.MaxSupportedZoomLevel})."));
        }
    }

    private static void ReportTileProgress(TileGenerationRequest request, TileProgressUpdate update) =>
        ReportProgress(request.Progress, request.OperationId, request.StartedAt,
            RasterImportPhase.GeneratingTiles, OperationStatus.Processing,
            $"Generated {update.TotalTiles} tiles (zoom {update.Zoom}: {update.InsertedInZoom})",
            rasterId: request.RasterId, tilesGenerated: update.TotalTiles);
}
