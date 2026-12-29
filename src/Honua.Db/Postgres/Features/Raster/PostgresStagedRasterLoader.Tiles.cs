// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.Raster;

internal sealed partial class PostgresStagedRasterLoader
{
    private const int DefaultBlockSize = 256;

    private async Task<List<int>> StreamAllTilesAsync(RasterWriteTarget target, CancellationToken cancellationToken)
    {
        var loadedFactors = new List<int>();
        var seenFactors = new HashSet<int>();
        foreach (var level in target.Load.Metadata.OverviewLevels)
        {
            var factor = level.Level == 0
                ? 1
                : ComputePowerOfTwoFactor(target.Load.Metadata, level);
            if (factor <= 0 || !seenFactors.Add(factor))
            {
                continue;
            }

            await StreamLevelTilesAsync(new LevelLoadContext
            {
                Target = target,
                Level = level,
                OverviewFactor = factor,
            }, cancellationToken).ConfigureAwait(false);
            loadedFactors.Add(factor);
        }

        if (loadedFactors.Count == 1 && Math.Max(target.Load.Metadata.Width, target.Load.Metadata.Height) > DefaultBlockSize)
        {
            var generated = await BuildMissingBlockOverviewsAsync(target, cancellationToken).ConfigureAwait(false);
            loadedFactors.AddRange(generated);
        }

        loadedFactors.Sort();
        return loadedFactors;
    }

    private async Task StreamLevelTilesAsync(LevelLoadContext context, CancellationToken cancellationToken)
    {
        var grid = ComputeLevelTileGrid(context);
        await using var insertCommand = CreateInsertBlockCommand(context.Target.Load.Connection, context.Target.Transaction);
        for (var row = 0; row < grid.Rows; row++)
        {
            for (var col = 0; col < grid.Cols; col++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await StreamSingleCellAsync(insertCommand, BuildTileReadContext(context, grid, (col, row)), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private static LevelTileGrid ComputeLevelTileGrid(LevelLoadContext context)
    {
        var meta = context.Target.Load.Metadata;
        var level = context.Level;
        var tileW = level.TileWidth > 0 ? level.TileWidth : meta.TileWidth;
        var tileH = level.TileHeight > 0 ? level.TileHeight : meta.TileHeight;
        return new LevelTileGrid
        {
            TileWidth = tileW,
            TileHeight = tileH,
            Cols = (level.Width + tileW - 1) / tileW,
            Rows = (level.Height + tileH - 1) / tileH,
            ScaleX = (meta.Extent.XMax - meta.Extent.XMin) / level.Width,
            ScaleY = -((meta.Extent.YMax - meta.Extent.YMin) / level.Height),
        };
    }

    private static TileReadContext BuildTileReadContext(
        LevelLoadContext context,
        LevelTileGrid grid,
        (int Col, int Row) cell) => new()
        {
            LevelContext = context,
            TileWidth = grid.TileWidth,
            TileHeight = grid.TileHeight,
            TileCols = grid.Cols,
            TileRows = grid.Rows,
            Col = cell.Col,
            Row = cell.Row,
            LevelScaleX = grid.ScaleX,
            LevelScaleY = grid.ScaleY,
        };

    private async Task StreamSingleCellAsync(
        DbCommand insertCommand,
        TileReadContext tileRead,
        CancellationToken cancellationToken)
    {
        var tileWkb = await ReadAndEncodeTileAsync(tileRead, cancellationToken).ConfigureAwait(false);
        if (tileWkb is null)
        {
            return;
        }

        var levelContext = tileRead.LevelContext;
        var insert = new BlockInsertValues
        {
            RasterId = levelContext.Target.RasterId,
            Factor = levelContext.OverviewFactor,
            TileWkb = tileWkb,
            BandNoData = levelContext.Target.Load.Grid.BandNoData,
        };
        await ExecuteInsertBlockAsync(insertCommand, insert, cancellationToken).ConfigureAwait(false);
    }

    private sealed class LevelTileGrid
    {
        public required int TileWidth { get; init; }
        public required int TileHeight { get; init; }
        public required int Cols { get; init; }
        public required int Rows { get; init; }
        public required double ScaleX { get; init; }
        public required double ScaleY { get; init; }
    }

    private async Task<byte[]?> ReadAndEncodeTileAsync(TileReadContext context, CancellationToken cancellationToken)
    {
        var meta = context.LevelContext.Target.Load.Metadata;
        var level = context.LevelContext.Level;
        var compression = string.IsNullOrEmpty(level.Compression) ? meta.Compression : level.Compression;
        var predictor = level.Predictor > 0 ? level.Predictor : meta.Predictor;
        var tileIndex = (context.Row * context.TileCols) + context.Col;

        if (meta.PlanarConfiguration == 2)
        {
            var planes = await ReadPlanarTileAsync(new TileDecodeRequest
            {
                ReadContext = context,
                BaseTileIndex = tileIndex,
                Compression = compression,
                Predictor = predictor,
            }, cancellationToken).ConfigureAwait(false);
            return planes is null ? null : PostgisRasterWkbEncoder.Encode(BuildWkbTile(context, null, planes));
        }

        var layout = new TilePixelLayout(context.TileWidth, meta.BandCount, meta.BitsPerSample, predictor, meta.IsLittleEndian);
        var chunky = await ReadSingleTileBytesAsync(new SingleTileReadRequest
        {
            Load = context.LevelContext.Target.Load,
            Level = level,
            TileIndex = tileIndex,
            Compression = compression,
            Layout = layout,
        }, cancellationToken).ConfigureAwait(false);
        return chunky is null ? null : PostgisRasterWkbEncoder.Encode(BuildWkbTile(context, chunky, null));
    }

    private async Task<List<byte[]>?> ReadPlanarTileAsync(TileDecodeRequest request, CancellationToken cancellationToken)
    {
        var meta = request.ReadContext.LevelContext.Target.Load.Metadata;
        var tilesPerPlane = request.ReadContext.TileCols * request.ReadContext.TileRows;
        var layout = new TilePixelLayout(request.ReadContext.TileWidth, 1, meta.BitsPerSample, request.Predictor, meta.IsLittleEndian);
        var planes = new List<byte[]>(meta.BandCount);
        for (var band = 0; band < meta.BandCount; band++)
        {
            var bandBytes = await ReadSingleTileBytesAsync(new SingleTileReadRequest
            {
                Load = request.ReadContext.LevelContext.Target.Load,
                Level = request.ReadContext.LevelContext.Level,
                TileIndex = (band * tilesPerPlane) + request.BaseTileIndex,
                Compression = request.Compression,
                Layout = layout,
            }, cancellationToken).ConfigureAwait(false);
            if (bandBytes is null)
            {
                return null;
            }

            planes.Add(bandBytes);
        }

        return planes;
    }

    private static async Task<byte[]?> ReadSingleTileBytesAsync(
        SingleTileReadRequest request,
        CancellationToken cancellationToken)
    {
        if (request.TileIndex < 0
            || request.TileIndex >= request.Level.TileOffsets.Length
            || request.TileIndex >= request.Level.TileByteCounts.Length)
        {
            return null;
        }

        var byteCount = request.Level.TileByteCounts[request.TileIndex];
        var offset = request.Level.TileOffsets[request.TileIndex];
        if (byteCount <= 0 || offset < 0)
        {
            return null;
        }

        var raw = await request.Load.RangeSource.Reader.ReadRangeAsync(
            request.Load.RangeSource.Bucket, request.Load.RangeSource.Key, offset, byteCount, cancellationToken)
            .ConfigureAwait(false);
        var (decoded, contentType) = TileDecompressor.Decompress(raw, request.Compression, request.Layout, MaxSingleTileDecodedBytes);
        if (string.Equals(contentType, "image/jpeg", StringComparison.Ordinal))
        {
            throw new StagedRasterImportException(
                StagedRasterImportErrorKind.UnsupportedContent,
                "JPEG-compressed staged tiles must be normalized to DEFLATE or uncompressed COG tiles before PostGIS loading.");
        }

        return decoded;
    }

    private static PostgisRasterWkbTile BuildWkbTile(
        TileReadContext context,
        byte[]? chunky,
        IReadOnlyList<byte[]>? planar)
    {
        var load = context.LevelContext.Target.Load;
        var level = context.LevelContext.Level;
        return new PostgisRasterWkbTile
        {
            ActualWidth = Math.Min(context.TileWidth, level.Width - (context.Col * context.TileWidth)),
            ActualHeight = Math.Min(context.TileHeight, level.Height - (context.Row * context.TileHeight)),
            StoredTileWidth = context.TileWidth,
            BandCount = load.Metadata.BandCount,
            PixelType = load.Metadata.PixelType,
            BitsPerSample = load.Metadata.BitsPerSample,
            UpperLeftX = load.Metadata.Extent.XMin + (context.Col * context.TileWidth * context.LevelScaleX),
            UpperLeftY = load.Metadata.Extent.YMax + (context.Row * context.TileHeight * context.LevelScaleY),
            ScaleX = context.LevelScaleX,
            ScaleY = context.LevelScaleY,
            Srid = load.Grid.Srid,
            BandNoData = load.Grid.BandNoData,
            SourceIsLittleEndian = load.Metadata.IsLittleEndian,
            ChunkyPixels = chunky,
            PlanarBands = planar,
        };
    }

    private DbCommand CreateInsertBlockCommand(DbConnection connection, DbTransaction transaction)
    {
        var command = CreateSqlCommand(connection, transaction, $"""
            WITH b AS (SELECT encode(@tileWkb::bytea, 'hex')::raster AS rast)
            INSERT INTO {RasterBlocksTable} (raster_data_id, overview_factor, rast, extent, band_nodata)
            SELECT @rasterId, @factor, b.rast, ST_SetSRID(ST_Envelope(b.rast), 0), @bandNoData
            FROM b
            """);
        command.AddParameter("@rasterId", 0L);
        command.AddParameter("@factor", 1);
        command.AddParameter("@tileWkb", Array.Empty<byte>());
        command.AddParameter("@bandNoData", Array.Empty<double?>());
        return command;
    }

    private static async Task ExecuteInsertBlockAsync(
        DbCommand command,
        BlockInsertValues values,
        CancellationToken cancellationToken)
    {
        command.Parameters["@rasterId"].Value = values.RasterId;
        command.Parameters["@factor"].Value = values.Factor;
        command.Parameters["@tileWkb"].Value = values.TileWkb;
        command.Parameters["@bandNoData"].Value = values.BandNoData;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<int>> BuildMissingBlockOverviewsAsync(
        RasterWriteTarget target,
        CancellationToken cancellationToken)
    {
        var created = new List<int>();
        var currentMax = Math.Max(target.Load.Metadata.Width, target.Load.Metadata.Height);
        var prevFactor = 1;
        while (currentMax > DefaultBlockSize)
        {
            var nextFactor = prevFactor * 2;
            await InsertGeneratedBlockOverviewLevelAsync(target, (prevFactor, nextFactor), cancellationToken)
                .ConfigureAwait(false);
            created.Add(nextFactor);
            prevFactor = nextFactor;
            currentMax = (int)Math.Ceiling((double)Math.Max(target.Load.Metadata.Width, target.Load.Metadata.Height) / nextFactor);
        }

        return created;
    }

    private async Task InsertGeneratedBlockOverviewLevelAsync(
        RasterWriteTarget target,
        (int PreviousFactor, int NextFactor) factors,
        CancellationToken cancellationToken)
    {
        await using var command = CreateSqlCommand(target.Load.Connection, target.Transaction, $"""
            INSERT INTO {RasterBlocksTable} (raster_data_id, overview_factor, rast, extent, band_nodata)
            SELECT @rasterId, @nextFactor, resized, ST_SetSRID(ST_Envelope(resized), 0), @bandNoData
            FROM (
                SELECT ST_Tile(
                    ST_Resize(
                        ST_Union(b.rast),
                        GREATEST(1, ceil(@baseWidth::numeric / @nextFactor))::integer,
                        GREATEST(1, ceil(@baseHeight::numeric / @nextFactor))::integer,
                        'NearestNeighbour'),
                    @blockSize, @blockSize) AS resized
                FROM {RasterBlocksTable} b
                WHERE b.raster_data_id = @rasterId AND b.overview_factor = @prevFactor
            ) AS q
            WHERE resized IS NOT NULL
            """);
        command.CommandTimeout = OverviewComputeTimeoutSeconds;
        command.AddParameter("@rasterId", target.RasterId);
        command.AddParameter("@prevFactor", factors.PreviousFactor);
        command.AddParameter("@nextFactor", factors.NextFactor);
        command.AddParameter("@baseWidth", target.Load.Metadata.Width);
        command.AddParameter("@baseHeight", target.Load.Metadata.Height);
        command.AddParameter("@blockSize", DefaultBlockSize);
        command.AddParameter("@bandNoData", target.Load.Grid.BandNoData);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static int ComputePowerOfTwoFactor(CogMetadata baseMeta, CogOverviewLevel level)
    {
        if (level.Width <= 0 || level.Height <= 0)
        {
            return 0;
        }

        var ratio = Math.Max((double)baseMeta.Width / level.Width, (double)baseMeta.Height / level.Height);
        if (ratio <= 1.25d)
        {
            return 1;
        }

        var power = (int)Math.Round(Math.Log2(ratio));
        return power is >= 1 and <= 20 ? 1 << power : 0;
    }

    private sealed class BlockInsertValues
    {
        public required long RasterId { get; init; }
        public required int Factor { get; init; }
        public required byte[] TileWkb { get; init; }
        public required double?[] BandNoData { get; init; }
    }

    private sealed class LevelLoadContext
    {
        public required RasterWriteTarget Target { get; init; }
        public required CogOverviewLevel Level { get; init; }
        public required int OverviewFactor { get; init; }
    }

    private sealed class TileReadContext
    {
        public required LevelLoadContext LevelContext { get; init; }
        public required int TileWidth { get; init; }
        public required int TileHeight { get; init; }
        public required int TileCols { get; init; }
        public required int TileRows { get; init; }
        public required int Col { get; init; }
        public required int Row { get; init; }
        public required double LevelScaleX { get; init; }
        public required double LevelScaleY { get; init; }
    }

    private sealed class TileDecodeRequest
    {
        public required TileReadContext ReadContext { get; init; }
        public required int BaseTileIndex { get; init; }
        public required string Compression { get; init; }
        public required int Predictor { get; init; }
    }

    private sealed class SingleTileReadRequest
    {
        public required AtomicLoadContext Load { get; init; }
        public required CogOverviewLevel Level { get; init; }
        public required int TileIndex { get; init; }
        public required string Compression { get; init; }
        public required TilePixelLayout Layout { get; init; }
    }
}
