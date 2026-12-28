// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Raster.Rendering;
using Honua.Core.Features.Rasters.Warp;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Raster;

public sealed class RasterBlockRendererTests
{
    // protects=the number of output bands decides the picture; fails_when=bands are reordered, dropped or drawn in the wrong
    // channel; no_claim=band counts an image cannot hold, which are refused earlier.
    [UnitTheory]
    [InlineData("bands", "2", new byte[] { 20, 20, 20, 255 })]
    [InlineData("bidx", "3,2,1", new byte[] { 30, 20, 10, 255 })]
    [InlineData("bands", "1,2,3,4", new byte[] { 10, 20, 30, 40 })]
    public void RenderRgba_ByteBands_AreDrawnUnchanged(string parameter, string value, byte[] expected)
        => Render(Block(RasterSampleType.Unsigned8, [10], [20], [30], [40]), parameter, value).Should().Equal(expected);

    // protects=rescaled values land on the right colour; fails_when=values outside the range wrap or the range is
    // ignored; no_claim=rounding of other implementations.
    [UnitTest]
    public void RenderRgba_RescaleAndColormapName_IndexesTheTableAndClamps()
    {
        var viridis = RasterColormapCatalog.Find("viridis")!.Value.ToArray();

        var rgba = Render(Block(RasterSampleType.Floating32, [-5, 0, 50, 100, 900]), "rescale", "0,100", "colormapName", "viridis");

        rgba.Should().Equal([.. viridis[..4], .. viridis[..4], .. viridis[(127 * 4)..(128 * 4)], .. viridis[^4..], .. viridis[^4..]]);
    }

    // protects=pixels without a value are transparent, not a colour; fails_when=an infinite or undefined result is
    // drawn; no_claim=results that are finite but meaningless.
    [UnitTheory]
    [InlineData("b1/b2")]
    [InlineData("log(b2)")]
    [InlineData("b1;b1;b1/b2")]
    public void RenderRgba_UndefinedExpressionResult_IsTransparent(string expression)
    {
        var rgba = Render(Block(RasterSampleType.Floating32, [1, 1], [0, 1]), "expression", expression, "rescale", "0,1");

        rgba[..4].Should().Equal(0, 0, 0, 0);
        rgba[7].Should().Be(255);
    }

    // protects=band ratios are drawn at their exact value; fails_when=an operand, its order or the range is wrong
    // no_claim=ratios without a value.
    [UnitTest]
    public void RenderRgba_BandRatioWithRescale_DrawsTheRatio()
        => Render(Block(RasterSampleType.Unsigned8, [100, 0], [50, 150]), "expression", "(b1-b2)/(b1+b2)", "rescale", "-1,1")
            .Should().Equal(170, 170, 170, 255, 0, 0, 0, 255);

    // protects=missing data never enters a calculation or a picture; fails_when=the nodata code is drawn, or combined with a
    // valid band; no_claim=which code the source declares.
    [UnitTest]
    public void RenderRgba_NoDataCode_HidesSelectedBandsAndExpressionOperands()
    {
        var block = Block(RasterSampleType.Unsigned8, [7, 7, 9], [7, 5, 5]) with { NoData = 7 };

        Alphas(Render(block, "bands", "1")).Should().Equal(0, 0, 255);
        Alphas(Render(block, "bands", "2")).Should().Equal(0, 255, 255);
        Alphas(Render(block, "bands", "1,2,2")).Should().Equal(0, 255, 255);
        Alphas(Render(block, "expression", "b1+b2", "rescale", "0,255")).Should().Equal(0, 0, 255);
    }

    // protects=returnMask=false gives opaque tiles; fails_when=hidden pixels stay transparent or show the hidden
    // value; no_claim=formats without an alpha channel.
    [UnitTest]
    public void RenderRgba_ReturnMaskFalse_DrawsHiddenPixelsOpaqueBlack()
    {
        var block = Block(RasterSampleType.Unsigned8, [90, 90]) with { Mask = [0, 255] };

        Render(block, "return_mask", "false").Should().Equal(0, 0, 0, 255, 90, 90, 90, 255);
        Render(block, "return_mask", "true").Should().Equal(0, 0, 0, 0, 90, 90, 90, 255);
    }

    // protects=classified rasters use exactly the colours given; fails_when=unlisted values are interpolated or an interval
    // includes its upper bound; no_claim=continuous ramps, which come from colormapName.
    [UnitTest]
    public void RenderRgba_InlineColormap_ColoursListedValuesOnly()
    {
        var block = Block(RasterSampleType.Unsigned16, [1, 2, 300]);

        Render(block, "colormap", """{"1":[1,2,3],"300":[4,5,6,7]}""").Should().Equal(1, 2, 3, 255, 0, 0, 0, 0, 4, 5, 6, 7);
        Render(block, "colormap", "[[[0,2],[1,2,3,255]],[[2,300],[4,5,6,255]]]").Should().Equal(1, 2, 3, 255, 4, 5, 6, 255, 0, 0, 0, 0);
    }

    // protects=a colormap finds the decimal values its author wrote; fails_when=0.1 stored at single precision misses the
    // key 0.1; no_claim=values that differ by more than single precision.
    [UnitTest]
    public void RenderRgba_FractionalColormapKeys_MatchSinglePrecisionValues()
    {
        const string colormap = """{"0.1":[1,2,3]}""";

        Render(Block(RasterSampleType.Floating32, [0.1f]), "colormap", colormap).Should().Equal(1, 2, 3, 255);
        Render(Block(RasterSampleType.Unsigned8, [1]), "expression", "b1/10", "colormap", colormap).Should().Equal(1, 2, 3, 255);
    }

    // protects=specs with one hash draw one picture; fails_when=keys that meet at single precision depend on the order they
    // were written in, which the hash does not record; no_claim=which of the two colours wins.
    [UnitTest]
    public void RenderRgba_KeysEqualAtSinglePrecisionInAnotherOrder_DrawTheSamePicture()
    {
        var block = Block(RasterSampleType.Floating32, [0.1f]);

        Render(block, "colormap", """{"0.10000000149011612":[0,0,255],"0.1":[255,0,0]}""")
            .Should().Equal(Render(block, "colormap", """{"0.1":[255,0,0],"0.10000000149011612":[0,0,255]}"""));
    }

    // protects=a sample equal to an interval's lower bound gets its colour; fails_when=0.7 at single precision falls below
    // the bound 0.7; no_claim=rescaled values, which are whole levels.
    [UnitTest]
    public void RenderRgba_FractionalIntervalBounds_IncludeSinglePrecisionValues()
    {
        const string intervals = "[[[0.5,0.7],[4,5,6,255]],[[0.7,1],[1,2,3,255]]]";

        Render(Block(RasterSampleType.Floating32, [0.7f]), "colormap", intervals).Should().Equal(1, 2, 3, 255);
        Render(Block(RasterSampleType.Unsigned8, [7]), "expression", "b1/10", "colormap", intervals).Should().Equal(1, 2, 3, 255);
    }

    // protects=an expression never uses a pixel with missing data; fails_when=a branch that skips the missing band draws
    // the pixel on some routes; no_claim=bands the expression does not name.
    [UnitTest]
    public void RenderRgba_ExpressionNamingAMissingBand_IsTransparentWhicheverBranchRuns()
    {
        var block = Block(RasterSampleType.Unsigned8, [7, 9], [5, 5]) with { NoData = 7 };

        Alphas(Render(block, "expression", "where(b2>0,b2,b1)", "rescale", "0,255")).Should().Equal(0, 255);
    }

    // protects=specs with one hash draw one picture; fails_when=overlapping intervals depend on the order they were written
    // in, which the hash does not record; no_claim=intervals with identical bounds.
    [UnitTest]
    public void RenderRgba_OverlappingIntervalsInAnotherOrder_DrawTheSamePicture()
    {
        var block = Block(RasterSampleType.Unsigned8, [5]);

        var first = Render(block, "colormap", "[[[0,10],[1,1,1,255]],[[4,6],[2,2,2,255]]]");
        var second = Render(block, "colormap", "[[[4,6],[2,2,2,255]],[[0,10],[1,1,1,255]]]");

        first.Should().Equal(second).And.Equal(2, 2, 2, 255);
    }

    // protects=a source read can fetch only the bands it needs; fails_when=band numbers are taken as positions in a partial
    // block; no_claim=which bands a source reader returns.
    [UnitTest]
    public void RenderRgba_BlockWithSomeBands_ResolvesBandNumbers()
    {
        var spec = Bind("bands", "7,2,7");

        RasterRenderRules.ReferencedBands(spec).Should().Equal(2, 7);
        RasterBlockRenderer.RenderRgba(Block(RasterSampleType.Unsigned8, [20], [70]), spec, new RasterBandSelection([2, 7]))
            .Should().Equal(70, 20, 70, 255);
    }

    // protects=requests that cannot give a picture are explained; fails_when=they are drawn anyway or under another
    // code; no_claim=requests whose parameters cannot be parsed.
    [UnitTheory]
    [InlineData("rescale_required", "Unsigned16/1", "colormapName=viridis")]
    [InlineData("rescale_required", "Floating32/3", "resampling=nearest")]
    [InlineData("rescale_required", "Unsigned8/4", "expression=b1+b2")]
    [InlineData("band_count_unsupported", "Unsigned8/2", "resampling=nearest")]
    [InlineData("band_count_unsupported", "Unsigned8/4", "bands=1,2")]
    [InlineData("band_count_unsupported", "Unsigned8/5", "bands=1,2,3,4,5")]
    [InlineData("band_count_unsupported", "Unsigned8/3", "colormapName=viridis")]
    [InlineData("invalid_parameter", "Unsigned8/3", "bands=4")]
    [InlineData("invalid_parameter", "Unsigned8/3", "expression=b4;b1;b1")]
    [InlineData("expression_invalid", "Unsigned8/3", "expression=red_b1")]
    [InlineData("expression_invalid", "Unsigned8/3", "expression=1")]
    [InlineData("expression_invalid", "Unsigned8/3", "expression=pi;0;0")]
    [InlineData("unsupported_parameter", "Unsigned8/3", "algorithm=hillshade")]
    [InlineData("unsupported_parameter", "Unsigned8/3", "algorithm_params={}")]
    public void Validate_RequestWithoutAPicture_IsRefused(string code, string source, string parameter)
    {
        var (type, bands) = (Enum.Parse<RasterSampleType>(source.Split('/')[0]), int.Parse(source.Split('/')[1], CultureInfo.InvariantCulture));

        RasterRenderRules.Validate(Bind(parameter.Split('=', 2)), new RasterSourceBands(bands, type))!.Code.Should().Be(code);
    }

    // protects=allowed requests are not refused; fails_when=a rule is stricter than documented; no_claim=the drawn picture.
    [UnitTheory]
    [InlineData(RasterSampleType.Unsigned8, 1, "colormapName", "viridis")]
    [InlineData(RasterSampleType.Unsigned8, 4, "resampling", "bilinear")]
    [InlineData(RasterSampleType.Unsigned16, 5, "bands", "5", "rescale", "0,1")]
    [InlineData(RasterSampleType.Unsigned16, 1, "colormap", """{"1":[1,2,3]}""")]
    [InlineData(RasterSampleType.Floating64, 12, "expression", "b12-b1", "rescale", "-1,1")]
    public void Validate_RequestWithAPicture_IsAccepted(RasterSampleType type, int bands, params string[] parameters)
        => RasterRenderRules.Validate(Bind(parameters), new RasterSourceBands(bands, type)).Should().BeNull();

    [UnitTest]
    public void RenderRgba_WhenCancelled_ThrowsOperationCanceledException()
    {
        var block = Block(RasterSampleType.Unsigned8, Enumerable.Repeat(42d, 256).ToArray());
        var spec = Bind("rescale", "0,255");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => RasterBlockRenderer.RenderRgba(new RasterRenderInput(block, spec, default), cts.Token);

        act.Should().Throw<OperationCanceledException>();
    }

    private static byte[] Render(RasterBlock block, params string[] parameters)
        => RasterBlockRenderer.RenderRgba(block, Bind(parameters), default);

    private static RasterRenderSpec Bind(params string[] pairs)
    {
        var bound = RasterRenderSpecQueryBinder.TryBind(pairs.Chunk(2).ToDictionary(
            static pair => pair[0],
            static pair => (IReadOnlyList<string>)[pair[1]]));
        bound.Error.Should().BeNull();
        return bound.Spec!;
    }

    private static byte[] Alphas(byte[] rgba) => rgba.Chunk(4).Select(static pixel => pixel[3]).ToArray();

    private static RasterBlock Block(RasterSampleType type, params double[][] bands) => new()
    {
        Width = bands[0].Length,
        Height = 1,
        Bands = bands,
        Mask = Enumerable.Repeat(byte.MaxValue, bands[0].Length).ToArray(),
        SourceSampleType = type,
        BandNames = new string?[bands.Length],
    };
}
