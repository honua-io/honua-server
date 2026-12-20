// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.Raster.Rendering;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Raster;

public sealed class RasterRenderSpecTests
{
    [UnitTest]
    public void TryBind_NoRenderParameters_ReturnsDefaultWithNullHash()
    {
        // protects=default cache key compatibility; fails_when=absent params compute a hash; no_claim=tile route cache wiring.
        var query = new Dictionary<string, IReadOnlyList<string>> { ["tile"] = ["0/0/0"] };

        var result = RasterRenderSpecQueryBinder.TryBind(query);

        result.IsSuccess.Should().BeTrue();
        result.Spec!.IsDefault.Should().BeTrue();
        result.Spec.CanonicalHash.Should().BeNull();
    }

    [UnitTest]
    public void TryBind_ExplicitDefaultValuedParameter_IsNotDefaultAndHashes()
    {
        // protects=presence semantics for IsDefault; fails_when=explicit default omits hash; no_claim=HTTP response rendering.
        var query = new Dictionary<string, IReadOnlyList<string>> { ["resampling"] = ["nearest"] };

        var result = RasterRenderSpecQueryBinder.TryBind(query);

        result.IsSuccess.Should().BeTrue();
        result.Spec!.IsDefault.Should().BeFalse();
        result.Spec.CanonicalHash.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void TryBind_BandsAndBidxAliases_ProduceIdenticalCanonicalHash()
    {
        // protects=alias hash stability; fails_when=canonical and TiTiler aliases diverge; no_claim=Skia encoding output.
        var canonical = Bind(new() { ["bands"] = ["3,2,1"] });
        var alias = Bind(new() { ["bidx"] = ["3", "2", "1"] });

        canonical.Bands.Should().Equal(3, 2, 1);
        alias.Bands.Should().Equal(3, 2, 1);
        canonical.CanonicalHash.Should().Be(alias.CanonicalHash);
    }

    [UnitTest]
    public void TryBind_ConflictingCanonicalAndAlias_FailsNamingBoth()
    {
        // protects=fail-closed alias conflicts; fails_when=one alias silently wins; no_claim=HTTP status mapping.
        var result = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            ["bands"] = ["1"],
            ["bidx"] = ["2"],
        });

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be("conflicting_parameter");
        result.Error.Message.Should().Contain("bands").And.Contain("bidx");
    }

    [UnitTheory]
    [InlineData("color_formula")]
    [InlineData("unscale")]
    [InlineData("reproject")]
    public void TryBind_UnsupportedTiTilerParameter_ReturnsUnsupportedParameter(string parameter)
    {
        // protects=no silent drop of unsupported params; fails_when=unsupported param is ignored; no_claim=future implementation.
        var result = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            [parameter] = ["gamma RGB 3.5"],
        });

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be("unsupported_parameter");
    }

    [UnitTest]
    public void TryBind_RescaleOver16Entries_ReturnsUnsupportedParameter()
    {
        // protects=bounded rescale count; fails_when=over-limit rescale is accepted; no_claim=per-band rescale math.
        var values = Enumerable.Range(0, 17).Select(static i => $"{i},{i + 1}").ToArray();
        var result = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            ["rescale"] = values,
        });

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be("unsupported_parameter");
    }

    [UnitTest]
    public void TryBind_MutuallyExclusiveParameters_ReturnConflictingParameter()
    {
        // protects=spec mutual exclusion; fails_when=bands+expression or colormapName+colormap both accepted; no_claim=route binding.
        var bandsAndExpr = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            ["bands"] = ["1"],
            ["expression"] = ["b1+1"],
        });
        var bothColormaps = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            ["colormapName"] = ["viridis"],
            ["colormap"] = ["""{"0":[0,0,0,255]}"""],
        });

        bandsAndExpr.Error!.Code.Should().Be("conflicting_parameter");
        bothColormaps.Error!.Code.Should().Be("conflicting_parameter");
    }

    [UnitTest]
    public void CanonicalHash_NormalizesWhitespaceCaseColormapOrderAndAlgorithmParamsKeys()
    {
        // protects=canonical hash determinism; fails_when=formatting changes hash; no_claim=cache storage eviction.
        var first = Bind(new()
        {
            ["expression"] = ["(b4 - b3) / (b4 + b3)"],
            ["colormapName"] = ["RdYlGn"],
            ["nodata"] = ["NaN"],
            ["algorithmParams"] = ["""{"b":2,"a":1}"""],
        });
        var second = Bind(new()
        {
            ["expression"] = ["(b4-b3)/(b4+b3)"],
            ["colormap_name"] = ["rdylgn"],
            ["nodata"] = ["nan"],
            ["algorithm_params"] = ["""{"a":1,"b":2}"""],
        });

        first.CanonicalHash.Should().Be(second.CanonicalHash);
        first.ToCanonicalJson().Should().Contain("\"nodata\":\"nan\"");
    }

    [UnitTest]
    public void TryBind_InlineColormapBothTiTilerFormats_SortsEntriesDeterministically()
    {
        // protects=inline colormap normalization; fails_when=entry order changes hash; no_claim=palette rendering.
        var dictOrderA = Bind(new() { ["colormap"] = ["""{"10":[255,0,0,255],"0":[0,0,0]}"""] });
        var dictOrderB = Bind(new() { ["colormap"] = ["""{"0":[0,0,0,255],"10":[255,0,0,255]}"""] });
        var rangeForm = Bind(new() { ["colormap"] = ["""[[[0,5],[0,0,0,255]],[[5,10],[255,0,0,255]]]"""] });

        dictOrderA.CanonicalHash.Should().Be(dictOrderB.CanonicalHash);
        rangeForm.Colormap!.Entries.Should().HaveCount(2);
    }

    [UnitTheory]
    [InlineData("[[]]")]
    [InlineData("[[[],[0,0,0]]]")]
    [InlineData("[[[1]]]")]
    [InlineData("""{"NaN":[0,0,0]}""")]
    [InlineData("""{"1e500":[0,0,0]}""")]
    public void TryBind_MalformedOrNonFiniteInlineColormap_ReturnsInvalidParameter(string rawColormap)
    {
        // protects=colormap parser fail-closed; fails_when=malformed array or non-finite key throws/binds; no_claim=LUT rendering.
        var result = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            ["colormap"] = [rawColormap],
        });

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be("invalid_parameter");
    }

    [UnitTheory]
    [InlineData("resampling", "0")]
    [InlineData("resampling", "99")]
    [InlineData("format", "0")]
    [InlineData("format", "42")]
    public void TryBind_NumericEnumValue_ReturnsInvalidParameter(string parameter, string rawValue)
    {
        // protects=strict enum allowlist; fails_when=numeric string binds undefined enum; no_claim=encoder selection.
        var result = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            [parameter] = [rawValue],
        });

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be("invalid_parameter");
    }

    [UnitTest]
    public void ParseAndEvaluate_NdviAndMultiBandAndFunctions_MatchExpectedValues()
    {
        // protects=expression evaluation semantics; fails_when=precedence or function math wrong; no_claim=Skia image encoding.
        var ndvi = RasterExpression.Parse("(b4-b3)/(b4+b3)");
        var ndviValue = RasterExpressionEvaluator.EvaluatePixel(ndvi, (_, band) => band == 4 ? 0.8 : 0.2);
        ndviValue.Should().ContainSingle().Which.Should().BeApproximately(0.6, 1e-12);

        var multi = RasterExpression.Parse("2**3**2; where(b1>0, clip(b2,0,10), -1); abs(-5) + sqrt(9)");
        var outputs = RasterExpressionEvaluator.EvaluatePixel(multi, (_, band) => band == 1 ? 1 : 25);
        outputs.Should().Equal(512.0, 10.0, 8.0);
    }

    [UnitTest]
    public void EvaluatePixel_DivisionByZeroLogNonPositiveAndSqrtNegative_ReturnNaNMask()
    {
        // protects=masking invalid math results; fails_when=Inf or NaN leaks as finite value; no_claim=alpha channel byte packing.
        var divZero = RasterExpressionEvaluator.EvaluatePixel(RasterExpression.Parse("b1/b2"), (_, b) => b == 1 ? 5 : 0);
        var badLog = RasterExpressionEvaluator.EvaluatePixel(RasterExpression.Parse("log(b1)"), (_, _) => 0);
        var badSqrt = RasterExpressionEvaluator.EvaluatePixel(RasterExpression.Parse("sqrt(b1)"), (_, _) => -1);

        double.IsNaN(divZero[0]).Should().BeTrue();
        double.IsNaN(badLog[0]).Should().BeTrue();
        double.IsNaN(badSqrt[0]).Should().BeTrue();
    }

    [UnitTest]
    public void Parse_NonChainingComparisonAndAssetBand_BehaveAsSpecified()
    {
        // protects=non-chaining comparisons and asset refs; fails_when=a<b<c accepted or asset ref lost; no_claim=STAC asset loading.
        var chained = () => RasterExpression.Parse("b1<b2<b3");
        chained.Should().Throw<RasterExpressionException>().Which.Code.Should().Be("expression_invalid");

        var assetExpr = RasterExpression.Parse("red_b1 + nir_b2");
        var value = RasterExpressionEvaluator.EvaluatePixel(assetExpr, (asset, band) => asset == "red" && band == 1 ? 3 : 7);
        value.Should().Equal(10.0);
    }

    [UnitTest]
    public void Parse_ExpressionLimits_ThrowWithPosition()
    {
        // protects=parse-time resource bounds; fails_when=oversized AST or input parses; no_claim=runtime memory cap.
        var tooLong = new string('1', RasterExpressionLimits.MaxInfixLength + 1);
        var tooDeep = new string('(', 17) + "1" + new string(')', 17);
        var tooManyOutputs = "b1;b2;b3;b4;b5";
        var tooManyBands = string.Join('+', Enumerable.Range(1, 17).Select(static i => $"b{i}"));
        var tooManyNodes = string.Join('+', Enumerable.Repeat("1", 65));

        foreach (var expr in new[] { tooLong, tooDeep, tooManyOutputs, tooManyBands, tooManyNodes })
        {
            var act = () => RasterExpression.Parse(expr);
            var ex = act.Should().Throw<RasterExpressionException>().Which;
            ex.Code.Should().Be("expression_invalid");
            ex.Position.Should().NotBeNull();
        }
    }

    [UnitTest]
    public void Parse_DeterministicFuzzInputs_NeverThrowUnexpectedOrExceedBudget()
    {
        // protects=parser robustness; fails_when=unexpected exception or slow parse occurs; no_claim=exhaustive formal proof.
        var rng = new Random(6911);
        var tokens = new[] { "b1", "b2", "b3", "1", "2.5", "pi", "+", "-", "*", "/", "**", "%", "<", "==", "&", "|", "~", "(", ")", ",", ";", "abs(", "where(", "clip(" };
        var sw = new Stopwatch();
        for (var i = 0; i < 1000; i++)
        {
            var len = rng.Next(1, 16);
            var input = string.Concat(Enumerable.Range(0, len).Select(_ => tokens[rng.Next(tokens.Length)]));
            sw.Restart();
            try
            {
                _ = RasterExpression.Parse(input);
            }
            catch (RasterExpressionException)
            {
                // Expected for invalid generated strings.
            }

            sw.Stop();
            sw.ElapsedMilliseconds.Should().BeLessThan(50, "parse time must stay bounded for '{0}'", input);
        }
    }

    private static RasterRenderSpec Bind(Dictionary<string, IReadOnlyList<string>> query)
    {
        var result = RasterRenderSpecQueryBinder.TryBind(query);
        result.IsSuccess.Should().BeTrue(result.Error?.Message);
        return result.Spec!;
    }
}
