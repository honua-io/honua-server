// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Rasters.Warp;
using Honua.Core.Features.Tiles;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Protocols.Cog;

internal sealed partial class CogWarpedTileReader : ICogWarpedReader
{
    internal const int MaxConcurrentRangeReads = 4;
    internal const string CompressedBudgetMessage =
        "The source tiles behind this tile exceed the compressed read limit; build overviews or request a higher zoom.";
    internal const string DecodedBudgetMessage =
        "The source pixels behind this tile exceed the decoded memory limit; build overviews, request a higher zoom or publish fewer bands.";
    internal const string UnsupportedCodecMessage = "The source tiles use a compression this server cannot decode.";

    private readonly IEnumerable<ICloudRangeReader> _rangeReaders;
    private readonly ITileMatrixSetRegistry _tileMatrixSets;
    private readonly CogControlGridTransformer _gridTransformer;
    private readonly RasterDynamicTilingOptions _options;

    public CogWarpedTileReader(
        IEnumerable<ICloudRangeReader> rangeReaders,
        ITileMatrixSetRegistry tileMatrixSets,
        CogControlGridTransformer gridTransformer,
        IOptions<RasterDynamicTilingOptions> options)
    {
        _rangeReaders = rangeReaders;
        _tileMatrixSets = tileMatrixSets;
        _gridTransformer = gridTransformer;
        _options = options.Value;
    }

    public async ValueTask<WarpedTileReadResult> ReadTileAsync(
        WarpedTileReadRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (RasterWarpPlanner.ValidateRequest(request.Window) is { } validationError)
        {
            throw new ArgumentException(validationError, nameof(request));
        }

        if (PrepareReadPlan(request.Registration, request.Window) is not { } prepared)
        {
            return new WarpedTileReadResult();
        }

        var mapping = await _gridTransformer.BuildGridAsync(prepared.GridRequest, cancellationToken).ConfigureAwait(false);
        if (mapping.Grid is not { } grid)
        {
            return new WarpedTileReadResult { Failure = mapping.Failure };
        }

        try
        {
            return await ExecuteWarpedReadAsync(prepared, (grid, request.AdmitAsync), cancellationToken).ConfigureAwait(false);
        }
        catch (UnsupportedTileCodecException)
        {
            return new WarpedTileReadResult { Failure = new CogTileFailure(CogTileFailureReason.UnsupportedCodec, UnsupportedCodecMessage) };
        }
    }

    private PreparedWarpRead? PrepareReadPlan(CogRegistration registration, RasterWindowRequest request)
    {
        if (registration.Metadata is not { } metadata || !HasValidExtent(metadata) || registration.ObjectETag is not { Length: > 0 } etag)
        {
            return null;
        }

        ValidateRequestedBands(request.BandIndexes, metadata.BandCount);
        if (ResolveTileBounds(request.Target) is not { } tile)
        {
            return null;
        }

        return new PreparedWarpRead
        {
            Registration = registration,
            Request = request,
            Metadata = metadata,
            ETag = etag,
            TileBounds = tile.Bounds,
            GridRequest = BuildGridRequest(request, metadata, (tile.Srid, tile.Bounds)),
        };
    }

    private async ValueTask<WarpedTileReadResult> ExecuteWarpedReadAsync(
        PreparedWarpRead prepared,
        (CogControlGrid Grid, Func<RasterWorkEstimate, CancellationToken, ValueTask<RasterAdmissionDecision?>>? AdmitAsync) execution,
        CancellationToken cancellationToken)
    {
        if (SelectOverview(prepared.Metadata, execution.Grid.OutputResolution) is not { } overview)
        {
            return new WarpedTileReadResult();
        }

        var levelMetadata = CogSupportMatrix.DescribeLevel(prepared.Metadata, overview);
        var sourceGrid = BuildSourceGridSpec(levelMetadata, overview);
        var sampleGrid = BuildSampleGrid(prepared, execution.Grid, sourceGrid);
        if (ComputePixelWindow(sampleGrid, sourceGrid) is not { } window)
        {
            return new WarpedTileReadResult();
        }

        var plan = RasterWarpPlanner.PlanSourceTiles(window, sourceGrid, prepared.Request.Resampling, _options.MaxSourceTilesPerOutputTile);
        if (plan.ExceededBudget)
        {
            return BudgetExceeded(RasterWarpPlanner.MissingOverviewMessage);
        }

        if (DecodedSampleBytes(levelMetadata, plan.Window, sampleGrid) > _options.MaxDecodedBytesPerOutputTile)
        {
            return BudgetExceeded(DecodedBudgetMessage);
        }

        var context = new WarpReadContext { Registration = prepared.Registration, Metadata = levelMetadata, Overview = overview, ETag = prepared.ETag };
        return await AdmitAndExecutePlanAsync(prepared, (context, sampleGrid, plan, execution.AdmitAsync), cancellationToken).ConfigureAwait(false);
    }

    private static WarpedTileReadResult BudgetExceeded(string message)
        => new() { Failure = new CogTileFailure(CogTileFailureReason.BudgetExceeded, message) };

    // Source and output planes are held as doubles together with the one stored tile being unpacked.
    private static double DecodedSampleBytes(CogMetadata metadata, SourcePixelWindow window, SampleCoordinateGrid output)
    {
        var sourcePixels = (window.MaxX - window.MinX) * (window.MaxY - window.MinY);
        var outputPixels = (double)output.OutputWidth * output.OutputHeight;
        var storedTilePixels = (double)metadata.TileWidth * metadata.TileHeight;
        return metadata.BandCount
            * (((sourcePixels + outputPixels) * sizeof(double)) + (storedTilePixels * Math.Max(1, metadata.BitsPerSample / 8)));
    }

    private async ValueTask<WarpedTileReadResult> AdmitAndExecutePlanAsync(
        PreparedWarpRead prepared,
        (WarpReadContext Context, SampleCoordinateGrid SampleGrid, SourceTilePlan Source, Func<RasterWorkEstimate, CancellationToken, ValueTask<RasterAdmissionDecision?>>? AdmitAsync) plan,
        CancellationToken cancellationToken)
    {
        if (LocateStoredTiles(plan.Context, plan.Source.Tiles) is not { } stored)
        {
            return new WarpedTileReadResult { ReadFailed = true };
        }

        var coalesced = RasterWarpPlanner.CoalesceByteRanges(stored.Ranges);
        if (Math.Max(coalesced.Sum(static range => range.Length), stored.Ranges.Sum(static range => range.Length)) > _options.MaxCompressedBytesPerOutputTile)
        {
            return BudgetExceeded(CompressedBudgetMessage);
        }

        using var admission = plan.AdmitAsync is null
            ? null
            : await plan.AdmitAsync(BuildWorkEstimate(prepared, stored.Ranges, coalesced.Count), cancellationToken).ConfigureAwait(false);
        if (admission is not null && !admission.IsAdmitted)
        {
            return new WarpedTileReadResult { AdmissionDenial = admission };
        }

        var assembled = await ReadAndAssemblePlanesAsync(plan.Context, (stored, coalesced, plan.Source.Window), cancellationToken).ConfigureAwait(false);
        return assembled is null
            ? new WarpedTileReadResult { ReadFailed = true }
            : new WarpedTileReadResult { Block = BuildRasterBlock(prepared, assembled, plan.SampleGrid) };
    }

    // WebMercatorQuad is defined at every zoom the tile routes accept, beyond the levels the registry lists.
    private (int Srid, TileBounds Bounds)? ResolveTileBounds(RasterWindowTileTarget target)
    {
        if (string.Equals(target.TileMatrixSetId, TileMatrixSetRegistry.WebMercatorQuadId, StringComparison.OrdinalIgnoreCase))
        {
            return (3857, TileMath.GetTileBounds(target.TileCol, target.TileRow, target.TileMatrix));
        }

        return _tileMatrixSets.TryGetGeometry(target.TileMatrixSetId, target.TileMatrix, out var geometry)
            && geometry.GetTileBounds(target.TileCol, target.TileRow, target.TileMatrix) is { } bounds
            ? (geometry.Srid, bounds)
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
            Bounds = ExpandBounds(target.Bounds, request.TileSize, request.BufferPixels),
            OutputPixelSizeX = (target.Bounds.XMax - target.Bounds.XMin) / request.TileSize,
            OutputPixelSizeY = (target.Bounds.YMax - target.Bounds.YMin) / request.TileSize,
            OutputSrid = target.OutputSrid,
            SourceSrid = metadata.Srid,
            SourceExtent = metadata.Extent,
            SourcePixelSizeX = (metadata.Extent.XMax - metadata.Extent.XMin) / metadata.Width,
            SourcePixelSizeY = (metadata.Extent.YMax - metadata.Extent.YMin) / metadata.Height,
        };

    private static CogOverviewLevel? SelectOverview(CogMetadata metadata, double outputResolution)
    {
        var candidates = metadata.OverviewLevels
            .Select(level => ((metadata.Extent.XMax - metadata.Extent.XMin) / level.Width,
                (metadata.Extent.YMax - metadata.Extent.YMin) / level.Height))
            .ToArray();
        var selectedIndex = double.IsFinite(outputResolution)
            ? OverviewLevelSelector.SelectByResolution(outputResolution, candidates)
            : -1;
        return selectedIndex >= 0
            ? metadata.OverviewLevels[selectedIndex]
            : metadata.OverviewLevels.FirstOrDefault(level => level.Level == 0);
    }

    private static SampleCoordinateGrid BuildSampleGrid(
        PreparedWarpRead prepared,
        CogControlGrid grid,
        SourceGridSpec source)
    {
        var request = prepared.Request;
        var bounds = prepared.TileBounds;
        var extent = prepared.Metadata.Extent;
        var size = request.TileSize + (2 * request.BufferPixels);
        var sx = new double[size * size];
        var sy = new double[size * size];
        var stepX = (bounds.XMax - bounds.XMin) / request.TileSize;
        var stepY = (bounds.YMax - bounds.YMin) / request.TileSize;
        var resX = (extent.XMax - extent.XMin) / source.Width;
        var resY = (extent.YMax - extent.YMin) / source.Height;
        for (var row = 0; row < size; row++)
        {
            var y = bounds.YMax - ((row - request.BufferPixels + 0.5) * stepY);
            for (var col = 0; col < size; col++)
            {
                var src = grid.Sample(bounds.XMin + ((col - request.BufferPixels + 0.5) * stepX), y);
                var idx = (row * size) + col;
                sx[idx] = (src.X - extent.XMin) / resX;
                sy[idx] = (extent.YMax - src.Y) / resY;
            }
        }

        return new SampleCoordinateGrid { OutputWidth = size, OutputHeight = size, SourceX = sx, SourceY = sy };
    }

    // Null when no output pixel centre falls inside the source.
    private static SourcePixelWindow? ComputePixelWindow(SampleCoordinateGrid grid, SourceGridSpec source)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (var i = 0; i < grid.SourceX.Length; i++)
        {
            var (x, y) = (grid.SourceX[i], grid.SourceY[i]);
            if (x >= 0 && x < source.Width && y >= 0 && y < source.Height)
            {
                minX = Math.Min(minX, x);
                minY = Math.Min(minY, y);
                maxX = Math.Max(maxX, x);
                maxY = Math.Max(maxY, y);
            }
        }

        return double.IsFinite(minX)
            ? new SourcePixelWindow
            {
                MinX = Math.Floor(minX),
                MinY = Math.Floor(minY),
                MaxX = Math.Floor(maxX) + 1.0,
                MaxY = Math.Floor(maxY) + 1.0,
            }
            : null;
    }

    private async ValueTask<AssembledPlanes?> ReadAndAssemblePlanesAsync(
        WarpReadContext context,
        (StoredTiles Stored, IReadOnlyList<ByteRange> Coalesced, SourcePixelWindow Window) plan,
        CancellationToken cancellationToken)
    {
        var reader = _rangeReaders.FirstOrDefault(r => r.Provider == context.Registration.Provider);
        if (reader is null)
        {
            return null;
        }

        var pinned = new CogPinnedRangeReader(reader, context.ETag);
        var tileBytes = await ReadTilesBytesAsync((pinned, context), (plan.Stored.Ranges, plan.Coalesced), cancellationToken).ConfigureAwait(false);
        if (tileBytes is null)
        {
            return null;
        }

        var assembled = CreateWindowPlanes(context.Metadata, plan.Window);
        foreach (var (coord, rangeIndex) in plan.Stored.Image)
        {
            if (rangeIndex is { } index && !CopyTileIntoBands(context.Metadata, context.Overview, (tileBytes[index], coord, assembled)))
            {
                return null;
            }
        }

        foreach (var (coord, rangeIndex) in plan.Stored.Mask)
        {
            ApplyLevelMask(context, (rangeIndex is { } index ? tileBytes[index] : [], coord, assembled));
        }

        return assembled;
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

    private readonly record struct StoredTile(SourceTileCoord Coord, int? RangeIndex);

    private sealed record StoredTiles(IReadOnlyList<StoredTile> Image, IReadOnlyList<StoredTile> Mask, ByteRange[] Ranges);

    private sealed record AssembledPlanes
    {
        public required int OriginX { get; init; }
        public required int OriginY { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required List<double[]> Bands { get; init; }
    }
}
