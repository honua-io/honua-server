// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed class PostgresRasterStoreStretchTests
{
    [UnitTest]
    public void BuildStretchMapAlgebraExpression_LinearlyRescalesWithClamping()
    {
        var expression = PostgresRasterStore.BuildStretchMapAlgebraExpression(10, 210);

        expression.Should().Contain("[rast.val]");
        expression.Should().Contain("LEAST(255.0,");
        expression.Should().Contain("GREATEST(0.0,");
        expression.Should().Contain("10");
        expression.Should().Contain("210");
    }

    [UnitTest]
    public void BuildStretchMapAlgebraExpression_FormatsNegativeBoundsInvariant()
    {
        var expression = PostgresRasterStore.BuildStretchMapAlgebraExpression(-12.5, 87.25);

        // Negative/fractional elevation bounds must round-trip as plain decimals.
        expression.Should().Contain("-12.5");
        expression.Should().Contain("87.25");
        expression.Should().NotContain(",-"); // no thousands separators / locale commas
    }

    [UnitTest]
    public void BuildStretchedRasterExpression_SingleBand_WrapsInMapAlgebra()
    {
        var sql = PostgresRasterStore.BuildStretchedRasterExpression(
            "raster",
            new[] { new StretchBounds(0, 100) });

        sql.Should().StartWith("ST_MapAlgebra(raster, 1, '8BUI',");
        sql.Should().NotContain("ST_AddBand");
    }

    [UnitTest]
    public void BuildStretchedRasterExpression_MultiBand_CombinesWithAddBand()
    {
        var sql = PostgresRasterStore.BuildStretchedRasterExpression(
            "raster",
            new[] { new StretchBounds(0, 100), new StretchBounds(5, 95), new StretchBounds(1, 99) });

        sql.Should().StartWith("(WITH stretch_input AS MATERIALIZED (SELECT raster AS rast)");
        sql.Should().Contain("ST_AddBand(ST_MapAlgebra(stretch_input.rast, 1, '8BUI',");
        sql.Should().Contain("ST_MapAlgebra(stretch_input.rast, 2, '8BUI',");
        sql.Should().Contain("ST_MapAlgebra(stretch_input.rast, 3, '8BUI',");
        sql.Should().Contain("]::raster[])");
    }

    [UnitTest]
    public void Sample_StopsAtSamplerFunctionCalls()
    {
        var sql = RasterCorrectedNearestSql.Sample("source.rast", "target.rast", preserveCoverageMask: true);

        sql.Should().Be(
            "COALESCE(honua_raster.native_window_coverage_v1(source.rast, target.rast), " +
            "honua_raster.separable_nearest_coverage_v1(source.rast, target.rast), " +
            "honua_raster.general_nearest_coverage_v1(source.rast, target.rast))");
        sql.Should().NotContain("window_input");
        sql.Should().NotContain("sample_input");
        sql.Should().NotContain("nearest_input");
    }

    [UnitTest]
    public void BuildStretchedRasterExpression_CompleteSamplerOccursOnceForMultipleBands()
    {
        var sampler = RasterCorrectedNearestSql.Sample("source.rast", "target.rast");
        var sql = PostgresRasterStore.BuildStretchedRasterExpression(
            sampler, new[] { new StretchBounds(-17.25, 101), new StretchBounds(-4.5, 1100) });

        // Exercise the actual large production input, rather than a simple column.
        sql.Split(sampler, StringSplitOptions.None).Should().HaveCount(2);
        sql.Should().Contain("AS MATERIALIZED");
        sql.Should().Contain(PostgresRasterStore.BuildStretchMapAlgebraExpression(-17.25, 101));
        sql.Should().Contain(PostgresRasterStore.BuildStretchMapAlgebraExpression(-4.5, 1100));
        sql.Should().Contain("ST_MapAlgebra(stretch_input.rast, 2, '8BUI'");
    }

    [UnitTest]
    public void BuildStretchedRasterExpression_NoBounds_ReturnsBaseExpression()
    {
        var sql = PostgresRasterStore.BuildStretchedRasterExpression("raster", Array.Empty<StretchBounds>());

        sql.Should().Be("raster");
    }

    [UnitTest]
    public void ResolveStretchBounds_MinMax_UsesStatisticsRange()
    {
        var stretch = new RasterStretch { StretchType = RasterStretchType.MinMax };
        var stat = new RasterStatistics { Band = 1, MinValue = 12, MaxValue = 240 };

        var bounds = PostgresRasterStore.ResolveStretchBounds(stretch, 0, stat, histogram: null);

        bounds.Lo.Should().Be(12);
        bounds.Hi.Should().Be(240);
    }

    [UnitTest]
    public void ResolveStretchBounds_StandardDeviation_ClampsToStatisticsRange()
    {
        var stretch = new RasterStretch
        {
            StretchType = RasterStretchType.StandardDeviation,
            NumberOfStandardDeviations = 2,
        };
        var stat = new RasterStatistics
        {
            Band = 1,
            MinValue = 50,
            MaxValue = 150,
            MeanValue = 100,
            StandardDeviation = 40,
        };

        var bounds = PostgresRasterStore.ResolveStretchBounds(stretch, 0, stat, histogram: null);

        // mean ± 2σ = [20, 180], clamped to the band's [50, 150].
        bounds.Lo.Should().Be(50);
        bounds.Hi.Should().Be(150);
    }

    [UnitTest]
    public void ResolveStretchBounds_StandardDeviation_WithoutStatisticsRange_IsUnclamped()
    {
        var stretch = new RasterStretch
        {
            StretchType = RasterStretchType.StandardDeviation,
            NumberOfStandardDeviations = 2,
        };
        var stat = new RasterStatistics { Band = 1, MeanValue = 100, StandardDeviation = 40 };

        var bounds = PostgresRasterStore.ResolveStretchBounds(stretch, 0, stat, histogram: null);

        bounds.Lo.Should().Be(20);
        bounds.Hi.Should().Be(180);
    }

    [UnitTest]
    public void ResolveStretchBounds_PercentClip_UsesHistogramPercentiles()
    {
        var stretch = new RasterStretch
        {
            StretchType = RasterStretchType.PercentClip,
            MinPercent = 10,
            MaxPercent = 10,
        };
        var stat = new RasterStatistics { Band = 1, MinValue = 0, MaxValue = 100 };
        var histogram = new RasterHistogram
        {
            Band = 1,
            BinCount = 10,
            Min = 0,
            Max = 100,
            Counts = new long[] { 0, 0, 100, 0, 0, 0, 0, 0, 0, 0 },
        };

        var bounds = PostgresRasterStore.ResolveStretchBounds(stretch, 0, stat, histogram);

        // All mass sits in bin 2 ([20,30)); the 10% low/high cutoffs fall on that bin.
        bounds.Lo.Should().Be(20);
        bounds.Hi.Should().Be(30);
    }

    [UnitTest]
    public void ResolveStretchBounds_PercentClip_WithoutHistogram_FallsBackToMinMax()
    {
        var stretch = new RasterStretch { StretchType = RasterStretchType.PercentClip };
        var stat = new RasterStatistics { Band = 1, MinValue = 4, MaxValue = 96 };

        var bounds = PostgresRasterStore.ResolveStretchBounds(stretch, 0, stat, histogram: null);

        bounds.Lo.Should().Be(4);
        bounds.Hi.Should().Be(96);
    }

    [UnitTest]
    public void ResolveStretchBounds_ExplicitStatisticsOnRule_WinOverBandStatistics()
    {
        var stretch = new RasterStretch
        {
            StretchType = RasterStretchType.MinMax,
            StatisticsMin = new double[] { 30 },
            StatisticsMax = new double[] { 220 },
        };
        var stat = new RasterStatistics { Band = 1, MinValue = 0, MaxValue = 255 };

        var bounds = PostgresRasterStore.ResolveStretchBounds(stretch, 0, stat, histogram: null);

        bounds.Lo.Should().Be(30);
        bounds.Hi.Should().Be(220);
    }

    [UnitTest]
    public void ResolveStretchBounds_DegenerateRange_NudgesHighAboveLow()
    {
        var stretch = new RasterStretch { StretchType = RasterStretchType.MinMax };
        var stat = new RasterStatistics { Band = 1, MinValue = 42, MaxValue = 42 };

        var bounds = PostgresRasterStore.ResolveStretchBounds(stretch, 0, stat, histogram: null);

        bounds.Lo.Should().Be(42);
        bounds.Hi.Should().BeGreaterThan(bounds.Lo);
    }

    [UnitTest]
    public void BuildColormapText_OrdersStopsDescendingByValue()
    {
        var colormap = new RasterColormap
        {
            Entries =
            [
                new RasterColormapEntry(0, 0, 0, 0, 255),
                new RasterColormapEntry(100, 255, 255, 255, 255),
            ],
        };

        var text = PostgresRasterStore.BuildColormapText(colormap);

        var lines = text.Trim().Split('\n');
        lines[0].Should().Be("100 255 255 255 255");
        lines[1].Should().Be("0 0 0 0 255");
    }

    [UnitTest]
    public void BuildColormapExpression_WrapsBandOneInStColorMap()
    {
        var colormap = new RasterColormap
        {
            Entries = [new RasterColormapEntry(0, 1, 2, 3, 255)],
        };

        var sql = PostgresRasterStore.BuildColormapExpression("raster", colormap);

        sql.Should().StartWith("ST_ColorMap(raster, 1, '");
        sql.Should().EndWith("'INTERPOLATE')");
    }

    [UnitTest]
    public void BuildStretchBounds_ResolvesOneBoundsPerBand()
    {
        var stretch = new RasterStretch { StretchType = RasterStretchType.MinMax };
        var stats = new[]
        {
            new RasterStatistics { Band = 1, MinValue = 0, MaxValue = 100 },
            new RasterStatistics { Band = 2, MinValue = 10, MaxValue = 200 },
        };

        var bounds = PostgresRasterStore.BuildStretchBounds(stretch, stats, histograms: null);

        bounds.Should().HaveCount(2);
        bounds[0].Should().Be(new StretchBounds(0, 100));
        bounds[1].Should().Be(new StretchBounds(10, 200));
    }

    [UnitTest]
    public void BuildStretchedDisplayExpression_PngSingleBand_ClearsNoDataAndAddsAlphaMask()
    {
        var sql = PostgresRasterStore.BuildStretchedDisplayExpression(
            "raster",
            [new StretchBounds(10, 200)],
            RasterFormat.PNG);

        sql.Should().Contain("ST_SetBandNoDataValue(");
        sql.Should().Contain("NULL::double precision");
        sql.Should().Contain("ST_MapAlgebra(display_source.rast, 1, '8BUI', '255', 0)");
    }

    [UnitTest]
    public void BuildStretchedDisplayExpression_PngThreeBand_ClearsNoDataAndAddsAlphaMask()
    {
        var sql = PostgresRasterStore.BuildStretchedDisplayExpression(
            "raster",
            [new StretchBounds(10, 200), new StretchBounds(10, 200), new StretchBounds(10, 200)],
            RasterFormat.PNG);

        sql.Should().Contain("ST_SetBandNoDataValue(");
        sql.Should().Contain("ST_MapAlgebra(rast, 1, '8BUI', '255', 0)");
        sql.Should().Contain("ST_NumBands(rast) = 4");
        sql.Should().Contain("ST_BandNoDataValue(rast, 1) IS NOT NULL");
        sql.Should().Contain("ELSE ST_SetBandNoDataValue(");
    }

    [UnitTest]
    public void BuildStretchedDisplayExpression_PngThreeBandMosaic_MasksOnlyBandsTheSourcesDeclared()
    {
        var sql = PostgresRasterStore.BuildStretchedDisplayExpression(
            "raster",
            [new StretchBounds(10, 200), new StretchBounds(10, 200), new StretchBounds(10, 200)],
            new PostgresRasterStore.StretchedDisplayOptions
            {
                Format = RasterFormat.PNG,
                SourceNoDataBands = "source_nodata_bands"
            });

        sql.Should().Contain("WHEN TRUE = ANY(source_nodata_bands) THEN ST_AddBand(");
        sql.Should().Contain("CASE WHEN source_nodata_bands[2] THEN ST_BandNoDataValue(rast, 2) END");
        sql.Should().NotContain("ST_BandNoDataValue(rast, 1) IS NOT NULL");
    }

    [UnitTest]
    public void BuildStretchedDisplayExpression_Jpeg_DoesNotAddAlphaMask()
    {
        var sql = PostgresRasterStore.BuildStretchedDisplayExpression(
            "raster",
            [new StretchBounds(10, 200)],
            RasterFormat.JPEG);

        sql.Should().NotContain("ST_AddBand");
        sql.Should().NotContain("'255'");
    }

    [UnitTest]
    public void BuildByteDisplayExpression_PngSignedAndFloatWithNoData_AddsAlphaMask()
    {
        var pngSql = PostgresRasterStore.BuildByteDisplayExpression("raster", 1, RasterFormat.PNG);
        var jpegSql = PostgresRasterStore.BuildByteDisplayExpression("raster", 1, RasterFormat.JPEG);

        pngSql.Should().Contain("IN ('8BSI', '16BSI', '32BSI', '32BF', '64BF')");
        pngSql.Should().Contain("ST_BandNoDataValue(u.rast, 1) IS NOT NULL");
        pngSql.Should().Contain("ST_MapAlgebra(u.rast, 1, '8BUI', '255', 0)");
        jpegSql.Should().NotContain("'8BSI'");
    }

    [UnitTest]
    public void BuildTileDisplayRasterExpression_PngUnstretched_ConvertsByteRange16BitRgbToBytes()
    {
        var sql = PostgresRasterStore.BuildTileDisplayRasterExpression(
            "src.rast", "tile_ref.rast", RasterFormat.PNG, stretchBounds: null);

        sql.Should().Contain("ST_BandPixelType(u.rast, 1) = '16BUI'");
        sql.Should().Contain("ST_MapAlgebra(u.rast, 3, '8BUI'");
    }
}
