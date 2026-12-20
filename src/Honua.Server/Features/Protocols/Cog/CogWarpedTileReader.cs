// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Rasters.Warp;
using Honua.Core.Features.Tiles;

namespace Honua.Server.Features.Protocols.Cog;

internal sealed partial class CogWarpedTileReader : ICogWarpedReader
{
    private readonly IEnumerable<ICloudRangeReader> _rangeReaders;
    private readonly ITileMatrixSetRegistry _tileMatrixSets;
    private readonly CogControlGridTransformer _gridTransformer;

    public CogWarpedTileReader(
        IEnumerable<ICloudRangeReader> rangeReaders,
        ITileMatrixSetRegistry tileMatrixSets,
        CogControlGridTransformer gridTransformer)
    {
        _rangeReaders = rangeReaders;
        _tileMatrixSets = tileMatrixSets;
        _gridTransformer = gridTransformer;
    }

    public async ValueTask<RasterBlock?> ReadTileAsync(
        CogRegistration registration,
        RasterWindowRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(request);
        if (RasterWarpPlanner.ValidateRequest(request) is { } validationError)
        {
            throw new ArgumentException(validationError, nameof(request));
        }

        if (PrepareReadPlan(registration, request) is not { } prepared)
        {
            return null;
        }

        var grid = await _gridTransformer.BuildGridAsync(prepared.GridRequest, cancellationToken).ConfigureAwait(false);
        if (grid is null)
        {
            return null;
        }

        return await ExecuteWarpedReadAsync(prepared, grid, cancellationToken).ConfigureAwait(false);
    }

    private PreparedWarpRead? PrepareReadPlan(CogRegistration registration, RasterWindowRequest request)
    {
        if (registration.Metadata is not { } metadata || !HasValidExtent(metadata) || registration.ObjectETag is not { Length: > 0 } etag)
        {
            return null;
        }

        var geometry = ResolveGeometry(request.Target);
        if (geometry is null || TileMath.GetTileBounds(geometry, request.Target.TileCol, request.Target.TileRow, request.Target.TileMatrix) is not { } bounds)
        {
            return null;
        }

        return new PreparedWarpRead
        {
            Registration = registration,
            Request = request,
            Metadata = metadata,
            ETag = etag,
            TileBounds = bounds,
            GridRequest = BuildGridRequest(request, metadata, (geometry.Srid, bounds)),
        };
    }

    private async ValueTask<RasterBlock?> ExecuteWarpedReadAsync(
        PreparedWarpRead prepared,
        CogControlGrid grid,
        CancellationToken cancellationToken)
    {
        var overview = SelectOverview(prepared.Metadata, grid, prepared.TileBounds, prepared.Request.TileSize);
        if (overview is null)
        {
            return null;
        }

        var sourceGrid = BuildSourceGridSpec(prepared.Metadata, overview);
        var sampleGrid = BuildSampleGrid(prepared.Request, prepared.TileBounds, grid, (prepared.Metadata.Extent, sourceGrid));
        if (ComputePixelWindow(sampleGrid) is not { } window)
        {
            return null;
        }

        var plan = RasterWarpPlanner.PlanSourceTiles(window, sourceGrid, prepared.Request.Resampling);
        if (plan.ExceededBudget || plan.Tiles.Count == 0)
        {
            return null;
        }

        var context = new WarpReadContext { Registration = prepared.Registration, Metadata = prepared.Metadata, Overview = overview, ETag = prepared.ETag };
        var assembled = await ReadAndAssemblePlanesAsync(context, plan.Tiles, cancellationToken).ConfigureAwait(false);
        return assembled is null ? null : BuildRasterBlock(prepared.Request, prepared.Metadata, assembled, sampleGrid);
    }

    private GridGeometry? ResolveGeometry(RasterWindowTileTarget target)
    {
        if (_tileMatrixSets.TryGetGeometry(target.TileMatrixSetId, target.TileMatrix, out var geometry))
        {
            return geometry;
        }

        return string.Equals(target.TileMatrixSetId, "WebMercatorQuad", StringComparison.OrdinalIgnoreCase)
            && _tileMatrixSets.TryGetGeometry("WebMercatorQuad", Math.Max(target.TileMatrix, 0), out var fallback)
            ? fallback
            : null;
    }

    private static CogControlGridRequest BuildGridRequest(
        RasterWindowRequest request,
        CogMetadata metadata,
        (int OutputSrid, TileBounds Bounds) target)
        => new()
        {
            TileMatrixSetId = request.Target.TileMatrixSetId,
            TileMatrix = request.Target.TileMatrix,
            TileRow = request.Target.TileRow,
            TileCol = request.Target.TileCol,
            OutputSize = request.TileSize,
            BufferPixels = request.BufferPixels,
            Bounds = target.Bounds,
            OutputSrid = target.OutputSrid,
            SourceSrid = metadata.Srid,
            SourcePixelSizeX = (metadata.Extent.XMax - metadata.Extent.XMin) / metadata.Width,
            SourcePixelSizeY = (metadata.Extent.YMax - metadata.Extent.YMin) / metadata.Height,
        };

    private static CogOverviewLevel? SelectOverview(
        CogMetadata metadata,
        CogControlGrid grid,
        TileBounds bounds,
        int tileSize)
    {
        var cx = 0.5 * (bounds.XMin + bounds.XMax);
        var cy = 0.5 * (bounds.YMin + bounds.YMax);
        var px = (bounds.XMax - bounds.XMin) / tileSize;
        var py = (bounds.YMax - bounds.YMin) / tileSize;
        var p00 = grid.Sample(cx, cy);
        var p10 = grid.Sample(cx + px, cy);
        var p01 = grid.Sample(cx, cy - py);
        var outputRes = RasterWarpPlanner.ComputeOutputResolution(
            new Vector2D(p10.X - p00.X, p10.Y - p00.Y),
            new Vector2D(p01.X - p00.X, p01.Y - p00.Y));
        var candidates = metadata.OverviewLevels
            .Select(level => ((metadata.Extent.XMax - metadata.Extent.XMin) / level.Width,
                (metadata.Extent.YMax - metadata.Extent.YMin) / level.Height))
            .ToArray();
        var selectedIndex = OverviewLevelSelector.SelectByResolution(outputRes, candidates);
        return selectedIndex >= 0
            ? metadata.OverviewLevels[selectedIndex]
            : metadata.OverviewLevels.FirstOrDefault(level => level.Level == 0);
    }

    private static SampleCoordinateGrid BuildSampleGrid(
        RasterWindowRequest request,
        TileBounds bounds,
        CogControlGrid grid,
        (RasterExtent Extent, SourceGridSpec Source) source)
    {
        var size = request.TileSize + (2 * request.BufferPixels);
        var sx = new double[size * size];
        var sy = new double[size * size];
        var stepX = (bounds.XMax - bounds.XMin) / request.TileSize;
        var stepY = (bounds.YMax - bounds.YMin) / request.TileSize;
        var resX = (source.Extent.XMax - source.Extent.XMin) / source.Source.Width;
        var resY = (source.Extent.YMax - source.Extent.YMin) / source.Source.Height;
        for (var row = 0; row < size; row++)
        {
            var y = bounds.YMax - ((row - request.BufferPixels + 0.5) * stepY);
            for (var col = 0; col < size; col++)
            {
                var src = grid.Sample(bounds.XMin + ((col - request.BufferPixels + 0.5) * stepX), y);
                var idx = (row * size) + col;
                sx[idx] = (src.X - source.Extent.XMin) / resX;
                sy[idx] = (source.Extent.YMax - src.Y) / resY;
            }
        }

        return new SampleCoordinateGrid { OutputWidth = size, OutputHeight = size, SourceX = sx, SourceY = sy };
    }

    private static SourcePixelWindow? ComputePixelWindow(SampleCoordinateGrid grid)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (var i = 0; i < grid.SourceX.Length; i++)
        {
            if (double.IsFinite(grid.SourceX[i]) && double.IsFinite(grid.SourceY[i]))
            {
                minX = Math.Min(minX, grid.SourceX[i]);
                minY = Math.Min(minY, grid.SourceY[i]);
                maxX = Math.Max(maxX, grid.SourceX[i]);
                maxY = Math.Max(maxY, grid.SourceY[i]);
            }
        }

        return double.IsFinite(minX) ? new SourcePixelWindow { MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY } : null;
    }

    private async ValueTask<AssembledPlanes?> ReadAndAssemblePlanesAsync(
        WarpReadContext context,
        IReadOnlyList<SourceTileCoord> tiles,
        CancellationToken cancellationToken)
    {
        var reader = _rangeReaders.FirstOrDefault(r => r.Provider == context.Registration.Provider);
        if (reader is null)
        {
            return null;
        }

        var pinned = new CogPinnedRangeReader(reader, context.ETag);
        var tilesPerRow = (context.Overview.Width + context.Metadata.TileWidth - 1) / context.Metadata.TileWidth;
        var tileBytes = await ReadTilesBytesAsync(pinned, context, (tiles, tilesPerRow), cancellationToken).ConfigureAwait(false);
        if (tileBytes is null)
        {
            return null;
        }

        var minCol = tiles.Min(t => t.Col);
        var minRow = tiles.Min(t => t.Row);
        var width = (tiles.Max(t => t.Col) - minCol + 1) * context.Metadata.TileWidth;
        var height = (tiles.Max(t => t.Row) - minRow + 1) * context.Metadata.TileHeight;
        var bands = Enumerable.Range(0, context.Metadata.BandCount).Select(_ => new double[width * height]).ToList();
        var assembled = new AssembledPlanes { OriginX = minCol * context.Metadata.TileWidth, OriginY = minRow * context.Metadata.TileHeight, Width = width, Height = height, Bands = bands };
        for (var i = 0; i < tiles.Count; i++)
        {
            CopyTileIntoBands(context.Metadata, context.Overview, (tileBytes[i], tiles[i], assembled));
        }

        return assembled;
    }

    private static async ValueTask<byte[][]?> ReadTilesBytesAsync(
        CogPinnedRangeReader reader,
        WarpReadContext context,
        (IReadOnlyList<SourceTileCoord> Tiles, int TilesPerRow) layout,
        CancellationToken cancellationToken)
    {
        var ranges = BuildTileByteRanges(context.Overview, layout.Tiles, layout.TilesPerRow);
        if (ranges is null)
        {
            return null;
        }

        var coalesced = RasterWarpPlanner.CoalesceByteRanges(ranges);
        var chunks = new byte[coalesced.Count][];
        for (var i = 0; i < coalesced.Count; i++)
        {
            chunks[i] = await reader.ReadRangeAsync(
                context.Registration.Bucket,
                context.Registration.ObjectKey,
                coalesced[i].Offset,
                (int)coalesced[i].Length,
                cancellationToken).ConfigureAwait(false);
        }

        return SliceRanges(ranges, coalesced, chunks);
    }

    private static ByteRange[]? BuildTileByteRanges(CogOverviewLevel overview, IReadOnlyList<SourceTileCoord> tiles, int tilesPerRow)
    {
        var ranges = new ByteRange[tiles.Count];
        for (var i = 0; i < tiles.Count; i++)
        {
            var idx = (tiles[i].Row * tilesPerRow) + tiles[i].Col;
            if (idx < 0 || idx >= overview.TileOffsets.Length)
            {
                return null;
            }

            ranges[i] = new ByteRange(overview.TileOffsets[idx], overview.TileByteCounts[idx]);
        }

        return ranges;
    }

    private static byte[][] SliceRanges(ByteRange[] ranges, IReadOnlyList<ByteRange> coalesced, byte[][] chunks)
    {
        var result = new byte[ranges.Length][];
        for (var i = 0; i < ranges.Length; i++)
        {
            var cIdx = 0;
            while (coalesced[cIdx].End < ranges[i].End)
            {
                cIdx++;
            }

            var start = (int)(ranges[i].Offset - coalesced[cIdx].Offset);
            result[i] = chunks[cIdx].AsSpan(start, (int)ranges[i].Length).ToArray();
        }

        return result;
    }

    private static SourceGridSpec BuildSourceGridSpec(CogMetadata metadata, CogOverviewLevel overview)
        => new() { Width = overview.Width, Height = overview.Height, TileWidth = metadata.TileWidth, TileHeight = metadata.TileHeight };

    private static bool HasValidExtent(CogMetadata metadata)
        => metadata.Width > 0 && metadata.Height > 0 && metadata.Extent.XMax > metadata.Extent.XMin && metadata.Extent.YMax > metadata.Extent.YMin;

    private sealed record PreparedWarpRead
    {
        public required CogRegistration Registration { get; init; }
        public required RasterWindowRequest Request { get; init; }
        public required CogMetadata Metadata { get; init; }
        public required string ETag { get; init; }
        public required TileBounds TileBounds { get; init; }
        public required CogControlGridRequest GridRequest { get; init; }
    }

    private sealed record WarpReadContext
    {
        public required CogRegistration Registration { get; init; }
        public required CogMetadata Metadata { get; init; }
        public required CogOverviewLevel Overview { get; init; }
        public required string ETag { get; init; }
    }

    private sealed record AssembledPlanes
    {
        public required int OriginX { get; init; }
        public required int OriginY { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required List<double[]> Bands { get; init; }
    }
}
