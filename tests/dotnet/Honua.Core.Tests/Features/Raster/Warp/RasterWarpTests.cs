// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Warp;
using Honua.Core.Features.Rasters.Warp;

namespace Honua.Core.Tests.Features.Raster.Warp;

public sealed class RasterWarpTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void SelectByResolution_PicksCoarsestNotExceedingOutputAndBreaksTiesFiner()
    {
        var candidates = new (double, double)[] { (1.0, 1.0), (2.0, 2.0), (4.0, 4.0), (4.0, 4.0), (8.0, 8.0) };

        OverviewLevelSelector.SelectByResolution(5.0, candidates).Should().Be(2);
        OverviewLevelSelector.SelectByResolution(4.0, candidates).Should().Be(2);
        OverviewLevelSelector.SelectByResolution(0.5, candidates).Should().Be(-1);
        OverviewLevelSelector.SelectByResolution(0.0, candidates).Should().Be(-1);
        OverviewLevelSelector.SelectByResolution(double.NaN, candidates).Should().Be(-1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ValidateRequest_EnforcesTileSizeBufferAndBandBounds()
    {
        var target = new RasterWindowTileTarget("WebMercatorQuad", 8, 10, 20);
        var valid = new RasterWindowRequest(target, 256, [1, 2, 3], RasterResampling.Bilinear, null, 1);

        RasterWarpPlanner.ValidateRequest(valid).Should().BeNull();
        RasterWarpPlanner.ValidateRequest(valid with { TileSize = 512 }).Should().BeNull();
        RasterWarpPlanner.ValidateRequest(valid with { TileSize = 128 }).Should().Contain("256 or 512");
        RasterWarpPlanner.ValidateRequest(valid with { BufferPixels = 3 }).Should().Contain("BufferPixels");
        RasterWarpPlanner.ValidateRequest(valid with { BandIndexes = [0] }).Should().Contain("1-based");
        RasterWarpPlanner.ValidateRequest(valid with { BandIndexes = Enumerable.Range(1, 17).ToArray() }).Should().Contain("16");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ComputeOutputResolution_ReturnsGeometricMean()
    {
        var resolution = RasterWarpPlanner.ComputeOutputResolution(new Vector2D(3.0, 4.0), new Vector2D(0.0, 20.0));

        resolution.Should().BeApproximately(10.0, 1e-9);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void PlanSourceTiles_StraddlingFourTilesAndBudgetLimit_WorksCorrectly()
    {
        var grid = new SourceGridSpec(1024, 1024, 256, 256);
        var window = new SourcePixelWindow(200, 200, 300, 300);

        var ok = RasterWarpPlanner.PlanSourceTiles(window, grid, RasterResampling.Bilinear);
        ok.ExceededBudget.Should().BeFalse();
        ok.Tiles.Should().Equal(
            new SourceTileCoord(0, 0),
            new SourceTileCoord(1, 0),
            new SourceTileCoord(0, 1),
            new SourceTileCoord(1, 1));

        var overBudget = RasterWarpPlanner.PlanSourceTiles(new SourcePixelWindow(0, 0, 1024, 1024), grid, maxSourceTiles: 4);
        overBudget.ExceededBudget.Should().BeTrue();
        overBudget.ErrorMessage.Should().Be(RasterWarpPlanner.MissingOverviewMessage);

        var outside = RasterWarpPlanner.PlanSourceTiles(new SourcePixelWindow(2000, 2000, 2100, 2100), grid, RasterResampling.Nearest);
        outside.ExceededBudget.Should().BeFalse();
        outside.Tiles.Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void PlanSourceTiles_LargeGridExactBoundary_DoesNotIncludePastEndTile()
    {
        var grid = new SourceGridSpec(33_554_432, 33_554_432, 256, 256);
        var window = new SourcePixelWindow(33_554_176, 33_554_176, 33_554_432, 33_554_432);

        var plan = RasterWarpPlanner.PlanSourceTiles(window, grid, maxSourceTiles: 1);

        plan.ExceededBudget.Should().BeFalse();
        plan.Tiles.Should().Equal(new SourceTileCoord(131_071, 131_071));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void CoalesceByteRanges_MergesWithinGapAndPreservesLargerGaps()
    {
        var ranges = new ByteRange[]
        {
            new(200_000, 10_000),
            new(1_000, 5_000),
            new(10_000, 4_000),
            new(13_000, 5_000),
            new(0, 0),
        };

        var coalesced = RasterWarpPlanner.CoalesceByteRanges(ranges, maxGapBytes: 64 * 1024);

        coalesced.Should().Equal(new ByteRange(1_000, 17_000), new ByteRange(200_000, 10_000));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SampleNearest_UsesFloorPixelIsAreaConvention()
    {
        var plane = new SourceRasterPlane(2, 2, [10, 20, 30, 40]);

        RasterWarpResampler.SampleNearest(plane, 0.9, 0.9).Should().Be(new RasterSample(true, 10));
        RasterWarpResampler.SampleNearest(plane, 1.1, 0.2).Should().Be(new RasterSample(true, 20));
        RasterWarpResampler.SampleNearest(plane, 1.9, 1.9).Should().Be(new RasterSample(true, 40));
        RasterWarpResampler.SampleNearest(plane, -0.01, 0.5).IsValid.Should().BeFalse();
        RasterWarpResampler.SampleNearest(plane, 2.0, 0.5).IsValid.Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SampleBilinear_InterpolatesValidQuadAndNeverBleedsCheckerboardNoData()
    {
        var validPlane = new SourceRasterPlane(2, 2, [10, 20, 30, 40]);
        var center = RasterWarpResampler.SampleBilinear(validPlane, 1.0, 1.0);
        center.IsValid.Should().BeTrue();
        center.Value.Should().BeApproximately(25.0, 1e-9);

        // Checkerboard with nodata=0: bilinear falls back to nearest instead of blending 0.
        var checkerboard = new SourceRasterPlane(2, 2, [100, 0, 0, 200], NoData: 0);
        var nearValid = RasterWarpResampler.SampleBilinear(checkerboard, 0.6, 0.6);
        nearValid.Should().Be(new RasterSample(true, 100));

        var nearNoData = RasterWarpResampler.SampleBilinear(checkerboard, 1.4, 0.6);
        nearNoData.IsValid.Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ResamplePlane_SetsMaskZeroForNoDataAndOutside()
    {
        var source = new SourceRasterPlane(2, 1, [0, 42], NoData: 0);
        var grid = new SampleCoordinateGrid(3, 1, [0.5, 1.5, 2.5], [0.5, 0.5, 0.5]);

        var result = RasterWarpResampler.ResamplePlane(source, grid, RasterResampling.Nearest);

        result.Mask.Should().Equal(0, 255, 0);
        result.Values.Should().Equal(0, 42, 0);
    }
}
