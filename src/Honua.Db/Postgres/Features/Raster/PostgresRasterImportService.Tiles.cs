// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresRasterImportService
{
    private const int TileBatchSize = 64;
    private const int MaxPreGeneratedTilesPerZoom = 512;
    private const int MaxPreGeneratedTilesTotal = 2048;
    private const int TileBatchTimeoutSeconds = 120;
    private const int MaxSupportedTileZoom = 24;
    private const double WebMercatorWorldWidth = 40075016.686;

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

    private sealed class ZoomLevelWork
    {
        public required int Zoom { get; init; }
        public required List<TileEnvelopePart> EnvelopeParts { get; init; }
        public required IReadOnlyList<StretchBounds>? StretchBounds { get; init; }
        public required int TotalTiles { get; init; }
        public required List<int> SkippedZooms { get; init; }
    }

    private sealed class ZoomBatchWork
    {
        public required int Zoom { get; init; }
        public required List<(int X, int Y)> Tiles { get; init; }
        public required IReadOnlyList<StretchBounds>? StretchBounds { get; init; }
    }

    private async Task<int> GenerateAndStoreTilesAsync(TileGenerationRequest request, CancellationToken cancellationToken)
    {
        var statistics = await LoadBandStatisticsAsync(request, cancellationToken).ConfigureAwait(false);
        var stretchBounds = DefaultDisplayStretch.Resolve([.. statistics]);
        await RasterTileExecution.DisableJitAsync(request.Connection, request.Transaction, cancellationToken).ConfigureAwait(false);
        await ApplyTileGenerationTimeoutAsync(request.Connection, request.Transaction, cancellationToken).ConfigureAwait(false);
        var envelopeParts = await LoadMercatorEnvelopePartsAsync(request, cancellationToken).ConfigureAwait(false);

        var totalTiles = 0;
        var skippedZooms = new List<int>();
        foreach (var zoom in request.ZoomLevels.Distinct().Order())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var work = new ZoomLevelWork { Zoom = zoom, EnvelopeParts = envelopeParts, StretchBounds = stretchBounds, TotalTiles = totalTiles, SkippedZooms = skippedZooms };
            totalTiles += await ProcessZoomLevelAsync(request, work, cancellationToken).ConfigureAwait(false);
        }

        if (skippedZooms.Count > 0)
        {
            request.Warnings.Add(FormatSkippedZoomsWarning(skippedZooms));
        }

        return totalTiles;
    }

    private async Task<List<RasterStatistics>> LoadBandStatisticsAsync(
        TileGenerationRequest request,
        CancellationToken cancellationToken)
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

    private static async Task ApplyTileGenerationTimeoutAsync(
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = FormattableString.Invariant(
            $"SET LOCAL statement_timeout = {TileBatchTimeoutSeconds * 1000}");
        command.CommandTimeout = TileBatchTimeoutSeconds;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<TileEnvelopePart>> LoadMercatorEnvelopePartsAsync(TileGenerationRequest request, CancellationToken cancellationToken)
    {
        var parts = new List<TileEnvelopePart>();
        await using var command = request.Connection.CreateCommand();
        command.Transaction = request.Transaction;
        command.CommandTimeout = TileBatchTimeoutSeconds;
        command.CommandText = BuildMercatorEnvelopePartsSql(request.SourceSrid);
        command.AddParameter("@rasterId", request.RasterId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            parts.Add(new TileEnvelopePart { XMin = reader.GetDouble(0), YMin = reader.GetDouble(1), XMax = reader.GetDouble(2), YMax = reader.GetDouble(3) });
        }

        return parts;
    }

    private string BuildMercatorEnvelopePartsSql(int sourceSrid)
    {
        var mercatorEnvelope = GeographicSridClassifier.IsGeographicSrid(sourceSrid)
            || sourceSrid is 0 or RasterWebMercatorSql.TileSrid
            ? RasterWebMercatorSql.BuildEnvelopeExpression("r.envelope", sourceSrid)
            : RasterGridFrameSql.FootprintInCrs(
                "r.envelope",
                RasterWebMercatorSql.TileSrid.ToString(CultureInfo.InvariantCulture));
        return $"""
            SELECT ST_XMin(env_part.geom), ST_YMin(env_part.geom),
                   ST_XMax(env_part.geom), ST_YMax(env_part.geom)
            FROM {_rasterDataTable} r,
                 LATERAL ST_Dump({mercatorEnvelope}) AS env_part
            WHERE r.id = @rasterId
              AND NOT ST_IsEmpty(env_part.geom)
            """;
    }

    private async Task<int> ProcessZoomLevelAsync(
        TileGenerationRequest request,
        ZoomLevelWork work,
        CancellationToken cancellationToken)
    {
        if (work.Zoom is < 0 or > MaxSupportedTileZoom)
        {
            return 0;
        }

        if (work.Zoom == 0)
        {
            return await ProcessZoomZeroAsync(request, work, cancellationToken).ConfigureAwait(false);
        }

        var remainingBudget = Math.Max(0, MaxPreGeneratedTilesTotal - work.TotalTiles);
        var tiles = CollectBoundedZoomTiles(work.Zoom, work.EnvelopeParts, remainingBudget);
        if (tiles is null)
        {
            work.SkippedZooms.Add(work.Zoom);
            return 0;
        }

        if (tiles.Count == 0)
        {
            return 0;
        }

        var inserted = await InsertZoomTileBatchesAsync(
            request,
            new ZoomBatchWork { Zoom = work.Zoom, Tiles = tiles, StretchBounds = work.StretchBounds },
            cancellationToken).ConfigureAwait(false);
        ReportTileProgress(request, work.Zoom, (work.TotalTiles + inserted, inserted));
        return inserted;
    }

    private async Task<int> ProcessZoomZeroAsync(
        TileGenerationRequest request,
        ZoomLevelWork work,
        CancellationToken cancellationToken)
    {
        if (work.TotalTiles >= MaxPreGeneratedTilesTotal)
        {
            work.SkippedZooms.Add(0);
            return 0;
        }

        await using var command = request.Connection.CreateCommand();
        command.Transaction = request.Transaction;
        command.CommandTimeout = TileBatchTimeoutSeconds;
        command.CommandText = BuildTileInsertSql(
            "0, 0, 0",
            "ST_TileEnvelope(0, 0, 0)",
            ("", "", work.StretchBounds));
        command.AddParameter("@rasterId", request.RasterId);
        command.AddParameter("@rendererVersion", RasterCorrectedNearestSql.RendererVersion);
        var inserted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        ReportTileProgress(request, 0, (work.TotalTiles + inserted, inserted));
        return inserted;
    }

    private async Task<int> InsertZoomTileBatchesAsync(
        TileGenerationRequest request,
        ZoomBatchWork work,
        CancellationToken cancellationToken)
    {
        var commandText = BuildTileInsertSql(
            "@zoom, t.x, t.y",
            "ST_TileEnvelope(@zoom, t.x, t.y)",
            ("CROSS JOIN unnest(@tileXs::integer[], @tileYs::integer[]) AS t(x, y)",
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

    private static (int[] TileXs, int[] TileYs) SliceTileBatch(
        List<(int X, int Y)> tiles,
        int offset)
    {
        var count = Math.Min(TileBatchSize, tiles.Count - offset);
        var tileXs = new int[count];
        var tileYs = new int[count];
        for (var i = 0; i < count; i++)
        {
            tileXs[i] = tiles[offset + i].X;
            tileYs[i] = tiles[offset + i].Y;
        }

        return (tileXs, tileYs);
    }

    private string BuildTileInsertSql(
        string tileCoordsSelect,
        string envelope,
        (string BatchJoin, string WindowFilter, IReadOnlyList<StretchBounds>? StretchBounds) clause)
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

    private static List<(int X, int Y)>? CollectBoundedZoomTiles(
        int zoom,
        List<TileEnvelopePart> parts,
        int remainingBudget)
    {
        var cap = Math.Min(MaxPreGeneratedTilesPerZoom, remainingBudget);
        var tiles = new HashSet<(int X, int Y)>();
        foreach (var part in parts)
        {
            if (!TryAppendPartTiles(tiles, ComputeTileBounds(zoom, part), cap))
            {
                return null;
            }
        }

        var ordered = tiles.ToList();
        ordered.Sort();
        return ordered;
    }

    private static TileBounds ComputeTileBounds(int zoom, TileEnvelopePart part)
    {
        if (!double.IsFinite(part.XMin) || !double.IsFinite(part.YMin)
            || !double.IsFinite(part.XMax) || !double.IsFinite(part.YMax))
        {
            return TileBounds.Empty;
        }

        var tileCountPerAxis = 1L << zoom;
        var halfAxis = 1L << (zoom - 1);
        var tileSize = WebMercatorWorldWidth / tileCountPerAxis;
        return new TileBounds
        {
            MinX = Math.Max(0L, (long)Math.Floor(part.XMin / tileSize) + halfAxis),
            MaxX = Math.Min(tileCountPerAxis - 1, (long)Math.Floor(part.XMax / tileSize) + halfAxis),
            MinY = Math.Max(0L, halfAxis - (long)Math.Floor(part.YMax / tileSize) - 1),
            MaxY = Math.Min(tileCountPerAxis - 1, halfAxis - (long)Math.Floor(part.YMin / tileSize))
        };
    }

    private static bool TryAppendPartTiles(HashSet<(int X, int Y)> tiles, TileBounds bounds, int cap)
    {
        if (bounds.MinX > bounds.MaxX || bounds.MinY > bounds.MaxY)
        {
            return true;
        }

        var width = bounds.MaxX - bounds.MinX + 1;
        var height = bounds.MaxY - bounds.MinY + 1;
        if (width > cap || height > cap || width * height > cap)
        {
            return false;
        }

        for (var x = (int)bounds.MinX; x <= (int)bounds.MaxX; x++)
        {
            for (var y = (int)bounds.MinY; y <= (int)bounds.MaxY; y++)
            {
                tiles.Add((x, y));
            }
        }

        return tiles.Count <= cap;
    }

    private static string FormatSkippedZoomsWarning(List<int> skippedZooms) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Tile pre-generation skipped for zoom level(s) {string.Join(", ", skippedZooms.Select(static z => z.ToString(CultureInfo.InvariantCulture)))} because candidate tile counts exceed the import limit ({MaxPreGeneratedTilesPerZoom} per zoom, {MaxPreGeneratedTilesTotal} total); skipped zoom levels will render on demand.");

    private static void ReportTileProgress(TileGenerationRequest request, int zoom, (int Total, int Inserted) counts) =>
        ReportProgress(request.Progress, request.OperationId, request.StartedAt,
            RasterImportPhase.GeneratingTiles, OperationStatus.Processing,
            $"Generated {counts.Total} tiles (zoom {zoom}: {counts.Inserted})",
            rasterId: request.RasterId, tilesGenerated: counts.Total);
}
