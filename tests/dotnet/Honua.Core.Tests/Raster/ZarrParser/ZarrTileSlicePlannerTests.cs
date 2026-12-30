// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Rasters.Warp;
using Honua.TestKit.Attributes;
using Honua.TestKit.Formats;
using Xunit;
using RasterResampling = Honua.Core.Features.Raster.Rendering.RasterResampling;

namespace Honua.Core.Tests.Raster.ZarrParser;

public class ZarrTileSlicePlannerTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryPlan_TileWithinExtent_ResolvesSpatialWindow()
    {
        var metadata = await BuildMetadataAsync(
            ZarrFixtureBuilder.BuildGroupedZlib(
                root: "tiles/grid",
                rows: 8,
                cols: 8,
                chunkRows: 4,
                chunkCols: 4,
                sample: (r, c) => r + c,
                srid: 4326,
                xMin: 0,
                yMin: 0,
                xMax: 8,
                yMax: 8),
            "tiles/grid");

        // Bottom-left quadrant of the extent (x in [0,4], y in [0,4]).
        var bounds = new ZarrTileBounds(0, 0, 4, 4);
        var ok = ZarrTileSlicePlanner.TryPlan(
            metadata, variable: null, bounds, datetime: null, verticalIndex: null,
            maxOutputBytes: 1024 * 1024, out var slice, out var error);

        ok.Should().BeTrue(error);
        slice.Should().NotBeNull();
        var request = slice!.Plan.Request;
        // Y dimension is index 0 (row), X is index 1 (col).
        slice.YDimensionIndex.Should().Be(0);
        slice.XDimensionIndex.Should().Be(1);
        // X window [0,4); Y window covers the southern half -> rows [4,8).
        request.Start[1].Should().Be(0);
        request.Stop[1].Should().Be(4);
        request.Start[0].Should().Be(4);
        request.Stop[0].Should().Be(8);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryPlan_AscendingYAxis_UsesSouthToNorthStorageRows()
    {
        var metadata = (await BuildMetadataAsync(
            ZarrFixtureBuilder.BuildGroupedZlib(
                root: "tiles/ascending", rows: 8, cols: 8, chunkRows: 4, chunkCols: 4,
                sample: (r, c) => r + c, srid: 4326,
                xMin: 0, yMin: 0, xMax: 8, yMax: 8),
            "tiles/ascending")) with
        {
            YAxisAscending = true
        };

        var ok = ZarrTileSlicePlanner.TryPlan(
            metadata, variable: null, new ZarrTileBounds(0, 0, 4, 4),
            datetime: null, verticalIndex: null, maxOutputBytes: 1024 * 1024,
            out var slice, out var error);

        ok.Should().BeTrue(error);
        slice.Should().NotBeNull();
        slice!.Plan.Request.Start[0].Should().Be(0);
        slice.Plan.Request.Stop[0].Should().Be(4);
        slice.YAxisAscending.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryPlan_TileOutsideExtent_ReportsNoIntersection()
    {
        var metadata = await BuildMetadataAsync(
            ZarrFixtureBuilder.BuildGroupedZlib(
                root: "tiles/miss",
                rows: 8,
                cols: 8,
                chunkRows: 4,
                chunkCols: 4,
                sample: (r, c) => 1f,
                srid: 4326,
                xMin: 0,
                yMin: 0,
                xMax: 8,
                yMax: 8),
            "tiles/miss");

        var bounds = new ZarrTileBounds(100, 100, 110, 110);
        var ok = ZarrTileSlicePlanner.TryPlan(
            metadata, variable: null, bounds, datetime: null, verticalIndex: null,
            maxOutputBytes: 1024 * 1024, out var slice, out var error);

        ok.Should().BeFalse();
        slice.Should().BeNull();
        error.Should().Contain("does not intersect");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryPlan_NotGeoreferenced_Rejected()
    {
        var metadata = await BuildMetadataAsync(
            ZarrFixtureBuilder.BuildSingleVariableUncompressed(
                root: "tiles/plain",
                rows: 8,
                cols: 8,
                chunkRows: 4,
                chunkCols: 4,
                sample: (r, c) => 1f),
            "tiles/plain");

        var bounds = new ZarrTileBounds(0, 0, 4, 4);
        var ok = ZarrTileSlicePlanner.TryPlan(
            metadata, variable: null, bounds, datetime: null, verticalIndex: null,
            maxOutputBytes: 1024 * 1024, out _, out var error);

        ok.Should().BeFalse();
        error.Should().Contain("georeferenced");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryPlan_TimeAxis_ResolvesSingleTimeIndex()
    {
        var metadata = await BuildMetadataAsync(
            ZarrFixtureBuilder.BuildGroupedWithTime(
                root: "tiles/ts",
                timeSteps: 5,
                rows: 8,
                cols: 8,
                includeTemporalAttrs: true),
            "tiles/ts");

        var bounds = new ZarrTileBounds(-180, -90, 0, 90);
        var ok = ZarrTileSlicePlanner.TryPlan(
            metadata,
            variable: null,
            bounds,
            datetime: (new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero)),
            verticalIndex: null,
            maxOutputBytes: 4 * 1024 * 1024,
            out var slice,
            out var error);

        ok.Should().BeTrue(error);
        var request = slice!.Plan.Request;
        // time axis is dimension 0; 2026-01-03 is the 3rd sample (index 2).
        request.Start[0].Should().Be(2);
        request.Stop[0].Should().Be(3);
    }

    [UnitTest]
    public async Task TryPlan_TileMuchWiderThanCoverage_ClampsToFullGridWithoutIntOverflow()
    {
        var metadata = await BuildMetadataAsync(
            ZarrFixtureBuilder.BuildGroupedZlib(
                root: "tiles/overflow",
                rows: 8,
                cols: 8,
                chunkRows: 4,
                chunkCols: 4,
                sample: (r, c) => r + c,
                srid: 4326,
                xMin: 0,
                yMin: 0,
                xMax: 8,
                yMax: 8),
            "tiles/overflow");

        var bounds = new ZarrTileBounds(-1e12, -1e12, 1e12, 1e12);
        var ok = ZarrTileSlicePlanner.TryPlan(
            metadata, variable: null, bounds, datetime: null, verticalIndex: null,
            maxOutputBytes: 1024 * 1024, out var slice, out var error);

        ok.Should().BeTrue(error);
        slice!.Plan.Request.Start[1].Should().Be(0);
        slice.Plan.Request.Stop[1].Should().Be(8);
        slice.Plan.Request.Start[0].Should().Be(0);
        slice.Plan.Request.Stop[0].Should().Be(8);
    }

    [UnitTest]
    public async Task TryPlan_NonFiniteTileBounds_IsRejected()
    {
        var metadata = await BuildMetadataAsync(
            ZarrFixtureBuilder.BuildGroupedZlib(
                root: "tiles/nan",
                rows: 8,
                cols: 8,
                chunkRows: 4,
                chunkCols: 4,
                sample: (r, c) => r + c,
                srid: 4326,
                xMin: 0,
                yMin: 0,
                xMax: 8,
                yMax: 8),
            "tiles/nan");

        var ok = ZarrTileSlicePlanner.TryPlan(
            metadata, variable: null, new ZarrTileBounds(double.NaN, 0, 8, 8),
            datetime: null, verticalIndex: null, maxOutputBytes: 1024 * 1024,
            out var slice, out var error);

        ok.Should().BeFalse();
        slice.Should().BeNull();
        error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public async Task Plan_BilinearInteriorTile_WidensSliceByOneCellMarginOnEachSide()
    {
        var metadata = await BuildMetadataAsync(BuildGridObjects("tiles/bilinear-interior", 8), "tiles/bilinear-interior");
        var bounds = new ZarrTileBounds(2, 2, 4, 4);
        var result = ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = metadata,
            Bounds = bounds,
            MaxOutputBytes = 1024 * 1024,
            CellMargin = ZarrTileSlicePlanner.CellMarginFor(RasterResampling.Bilinear),
        });

        result.Error.Should().BeNull();
        result.Plan.Should().NotBeNull();
        var slice = result.Plan!;
        var request = slice.Plan.Request;
        request.Start[1].Should().Be(1);
        request.Stop[1].Should().Be(5);
        request.Start[0].Should().Be(3);
        request.Stop[0].Should().Be(7);
        slice.GridXMin.Should().Be(1.0);
        slice.GridYMax.Should().Be(5.0);
        slice.TileBounds.Should().Be(bounds);
    }

    [UnitTest]
    public async Task Plan_BilinearAndBicubicBoundaryTiles_ClampMarginToArrayBounds()
    {
        var metadata = await BuildMetadataAsync(BuildGridObjects("tiles/margin-clamp", 8), "tiles/margin-clamp");
        AssertBoundaryMarginClamping(metadata, (5, 8), (3, 8));
        AssertBoundaryMarginClamping(metadata with { YAxisAscending = true }, (0, 3), (0, 5));
    }

    [UnitTest]
    public async Task Plan_NonIntersectingOrNegativeMargin_FailsClosed()
    {
        var metadata = await BuildMetadataAsync(BuildGridObjects("tiles/margin-guard", 8), "tiles/margin-guard");

        var outside = ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = metadata,
            Bounds = new ZarrTileBounds(100, 100, 110, 110),
            MaxOutputBytes = 1024 * 1024,
            CellMargin = 2,
        });
        outside.Plan.Should().BeNull();
        outside.Error.Should().Contain("does not intersect");

        var act = () => ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = metadata,
            Bounds = new ZarrTileBounds(2, 2, 4, 4),
            MaxOutputBytes = 1024 * 1024,
            CellMargin = -1,
        });
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [UnitTest]
    public async Task BuildBlock_AdjacentBilinearTilesWithMargin_EliminatesEdgeSeam()
    {
        const string root = "tiles/bilinear-seam";
        var reader = new InMemoryZarrRangeReader(BuildGridObjects(root, 6, static (r, c) => (r * 10f) + (c * 10f)));
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", root);

        await AssertSeamlessAdjacentBilinearTilesAsync(reader, metadata, root);
        await AssertSeamlessAdjacentBilinearTilesAsync(reader, metadata with { YAxisAscending = true }, root);
    }

    [UnitTest]
    public async Task Plan_WindowAtExactByteLimit_KeepsMarginOutsideTheLimit()
    {
        const long requestedBytes = 6 * 6 * sizeof(float);
        var metadata = await BuildMetadataAsync(BuildGridObjects("tiles/margin-byte-limit", 8), "tiles/margin-byte-limit");
        var request = new ZarrTileSliceRequest
        {
            Metadata = metadata,
            Bounds = new ZarrTileBounds(1, 1, 7, 7),
            MaxOutputBytes = requestedBytes,
            CellMargin = 1,
        };

        var atLimit = ZarrTileSlicePlanner.Plan(request);
        var overLimit = ZarrTileSlicePlanner.Plan(request with { MaxOutputBytes = requestedBytes - 1 });

        atLimit.Error.Should().BeNull();
        atLimit.Plan!.Plan.Request.Start.Should().Equal(0, 0);
        atLimit.Plan.Plan.Request.Stop.Should().Equal(8, 8);
        atLimit.Plan.RequestedCells.Should().Be(new ZarrRequestedCells { XOffset = 1, YOffset = 1, Width = 6, Height = 6 });
        overLimit.Plan.Should().BeNull();
        overLimit.Error.Should().Contain("exceeding");
    }

    [UnitTest]
    public async Task Plan_MarginBeyondReadLimits_IsDroppedInsteadOfRefusingTheWindow()
    {
        var metadata = await BuildMetadataAsync(BuildGridObjects("tiles/margin-dropped", 8), "tiles/margin-dropped");
        var singleCellChunks = metadata with
        {
            Extent = metadata.Extent with { XMax = 70, YMax = 70 },
            Arrays = [metadata.Arrays[0] with { Shape = [70, 70], Chunks = [1, 1] }],
        };

        var smallByteLimit = ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = metadata,
            Bounds = new ZarrTileBounds(2, 2, 4, 4),
            MaxOutputBytes = 2 * 2 * sizeof(float),
            CellMargin = 1,
        });
        var fullChunkLimit = ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = singleCellChunks,
            Bounds = new ZarrTileBounds(3, 3, 67, 67),
            MaxOutputBytes = 1024 * 1024,
            CellMargin = 1,
        });

        smallByteLimit.Error.Should().BeNull();
        smallByteLimit.Plan!.Plan.Request.Start.Should().Equal(4, 2);
        smallByteLimit.Plan.Plan.Request.Stop.Should().Equal(6, 4);
        fullChunkLimit.Error.Should().BeNull();
        fullChunkLimit.Plan!.Plan.Request.Start.Should().Equal(3, 3);
        fullChunkLimit.Plan.Plan.Request.Stop.Should().Equal(67, 67);
    }

    private static void AssertBoundaryMarginClamping(
        ZarrStoreMetadata metadata,
        (int YStart, int YStop) expectedCornerY,
        (int YStart, int YStop) expectedBicubicY)
    {
        var cornerBilinear = ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = metadata,
            Bounds = new ZarrTileBounds(0, 0, 2, 2),
            MaxOutputBytes = 1024 * 1024,
            CellMargin = ZarrTileSlicePlanner.CellMarginFor(RasterResampling.Bilinear),
        });
        cornerBilinear.Error.Should().BeNull();
        var bilinearReq = cornerBilinear.Plan!.Plan.Request;
        bilinearReq.Start[1].Should().Be(0);
        bilinearReq.Stop[1].Should().Be(3);
        bilinearReq.Start[0].Should().Be(expectedCornerY.YStart);
        bilinearReq.Stop[0].Should().Be(expectedCornerY.YStop);

        var nearEdgeBicubic = ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = metadata,
            Bounds = new ZarrTileBounds(1, 1, 3, 3),
            MaxOutputBytes = 1024 * 1024,
            CellMargin = ZarrTileSlicePlanner.CellMarginFor(ResamplingAlgorithm.Bicubic),
        });
        nearEdgeBicubic.Error.Should().BeNull();
        var bicubicReq = nearEdgeBicubic.Plan!.Plan.Request;
        bicubicReq.Start[1].Should().Be(0);
        bicubicReq.Stop[1].Should().Be(5);
        bicubicReq.Start[0].Should().Be(expectedBicubicY.YStart);
        bicubicReq.Stop[0].Should().Be(expectedBicubicY.YStop);
    }

    private static async Task AssertSeamlessAdjacentBilinearTilesAsync(
        InMemoryZarrRangeReader reader,
        ZarrStoreMetadata metadata,
        string root)
    {
        var margin = ZarrTileSlicePlanner.CellMarginFor(RasterResampling.Bilinear);
        var leftBlock = await RenderBlockAsync((reader, metadata, root), new ZarrTileBounds(2, 2, 3, 3), margin);
        var rightBlock = await RenderBlockAsync((reader, metadata, root), new ZarrTileBounds(3, 2, 4, 3), margin);

        var row = 4 * 8;
        var leftWest = leftBlock.Bands[0][row];
        var leftSeam = leftBlock.Bands[0][row + 7];
        var rightSeam = rightBlock.Bands[0][row];
        var rightEast = rightBlock.Bands[0][row + 7];

        leftSeam.Should().BeGreaterThan(leftWest);
        rightEast.Should().BeGreaterThan(rightSeam);
        (rightSeam - leftSeam).Should().BeApproximately(10.0 / 8.0, 1e-6);
    }

    private static async Task<RasterBlock> RenderBlockAsync(
        (InMemoryZarrRangeReader Reader, ZarrStoreMetadata Metadata, string Root) source,
        ZarrTileBounds bounds,
        int cellMargin)
    {
        var planned = ZarrTileSlicePlanner.Plan(new ZarrTileSliceRequest
        {
            Metadata = source.Metadata,
            Bounds = bounds,
            MaxOutputBytes = 1024 * 1024,
            CellMargin = cellMargin,
        });
        planned.Plan.Should().NotBeNull(planned.Error);

        var subset = await new ZarrSubsetReader().ReadSubsetAsync(
            new ZarrSubsetReadParameters
            {
                Reader = source.Reader,
                Bucket = "bucket",
                RootPath = source.Root,
                Metadata = source.Metadata,
                Request = planned.Plan!.Plan.Request,
            },
            CancellationToken.None);

        return ZarrTileBlockBuilder.BuildBlock(new ZarrTileRenderInput
        {
            Result = subset,
            Slice = planned.Plan,
            Spec = new RasterRenderSpec { Resampling = RasterResampling.Bilinear },
            TileSize = 8,
        });
    }

    private static System.Collections.Generic.Dictionary<string, byte[]> BuildGridObjects(
        string root,
        int size,
        Func<int, int, float>? sample = null)
        => ZarrFixtureBuilder.BuildGroupedZlib(
            root: root, rows: size, cols: size, chunkRows: 4, chunkCols: 4,
            sample: sample ?? (static (r, c) => r + c),
            srid: 4326, xMin: 0, yMin: 0, xMax: size, yMax: size);

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryPlan_MissingOrUngeoreferencedExtent_RejectedAsNotGeoreferenced()
    {
        var metadata = await BuildMetadataAsync(
            ZarrFixtureBuilder.BuildGroupedZlib(
                root: "tiles/missing-extent",
                rows: 8,
                cols: 8,
                chunkRows: 4,
                chunkCols: 4,
                sample: (r, c) => r + c,
                srid: 4326,
                xMin: 0,
                yMin: 0,
                xMax: 8,
                yMax: 8),
            "tiles/missing-extent");

        var missingExtent = metadata with { Extent = default };
        var fallbackExtent = metadata with { Extent = new RasterExtent { XMin = 0, YMin = 0, XMax = 8, YMax = 8, Srid = 0 } };
        var bounds = new ZarrTileBounds(0, 0, 4, 4);

        var missingOk = ZarrTileSlicePlanner.TryPlan(
            missingExtent, variable: null, bounds, datetime: null, verticalIndex: null,
            maxOutputBytes: 1024 * 1024, out var missingSlice, out var missingError);
        var fallbackOk = ZarrTileSlicePlanner.TryPlan(
            fallbackExtent, variable: null, bounds, datetime: null, verticalIndex: null,
            maxOutputBytes: 1024 * 1024, out var fallbackSlice, out var fallbackError);

        missingOk.Should().BeFalse();
        missingSlice.Should().BeNull();
        missingError.Should().Contain("not georeferenced");
        fallbackOk.Should().BeFalse();
        fallbackSlice.Should().BeNull();
        fallbackError.Should().Contain("not georeferenced");
    }

    private static async Task<ZarrStoreMetadata> BuildMetadataAsync(System.Collections.Generic.Dictionary<string, byte[]> objects, string root)
    {
        var reader = new InMemoryZarrRangeReader(objects);
        return await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "bucket", root);
    }
}
