// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Rendering;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Raster;

public sealed class RasterRenderSpecTests
{
    [UnitTest]
    public void TryBind_NoRenderParameters_ReturnsDefaultWithNullHash()
    {
        var query = new Dictionary<string, IReadOnlyList<string>> { ["tile"] = ["0/0/0"] };

        var result = RasterRenderSpecQueryBinder.TryBind(query);

        result.IsSuccess.Should().BeTrue();
        result.Spec!.IsDefault.Should().BeTrue();
        result.Spec.CanonicalHash.Should().BeNull();
    }

    [UnitTest]
    public void TryBind_ExplicitDefaultValuedParameter_IsNotDefaultAndHashes()
    {
        var query = new Dictionary<string, IReadOnlyList<string>> { ["resampling"] = ["nearest"] };

        var result = RasterRenderSpecQueryBinder.TryBind(query);

        result.IsSuccess.Should().BeTrue();
        result.Spec!.IsDefault.Should().BeFalse();
        result.Spec.CanonicalHash.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void CanonicalHash_RecordCopyAfterHashRead_RecomputesForNewOptions()
    {
        var original = Bind(new() { ["format"] = ["png"] });
        var originalHash = original.CanonicalHash;
        var copied = original with { Format = RasterOutputFormat.Jpeg };

        copied.CanonicalHash.Should().NotBe(originalHash);
    }

    [UnitTest]
    public void TryBind_BandsAndBidxAliases_ProduceIdenticalCanonicalHash()
    {
        var canonical = Bind(new() { ["bands"] = ["3,2,1"] });
        var alias = Bind(new() { ["bidx"] = ["3", "2", "1"] });

        canonical.Bands.Should().Equal(3, 2, 1);
        alias.Bands.Should().Equal(3, 2, 1);
        canonical.CanonicalHash.Should().Be(alias.CanonicalHash);
    }

    [UnitTest]
    public void TryBind_ConflictingCanonicalAndAlias_FailsNamingBoth()
    {
        var result = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            ["bands"] = ["1"],
            ["bidx"] = ["2"],
        });

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be("conflicting_parameter");
        result.Error.Message.Should().Contain("bands").And.Contain("bidx");
    }

    [UnitTest]
    public void TryBind_AlgorithmParamsAliases_ComparesCaseSensitiveJsonSemantics()
    {
        var equivalent = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            ["algorithmParams"] = ["""{"b":2,"a":1}"""],
            ["algorithm_params"] = ["""{"a": 1, "b": 2}"""],
        });
        var conflicting = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            ["algorithmParams"] = ["""{"label":"A"}"""],
            ["algorithm_params"] = ["""{"label":"a"}"""],
        });

        equivalent.IsSuccess.Should().BeTrue();
        conflicting.IsSuccess.Should().BeFalse();
        conflicting.Error!.Code.Should().Be("conflicting_parameter");
    }

    [UnitTest]
    public void TryBind_AlgorithmParamsNumberVsString_PreservesJsonTypeInCanonicalHashAndAliasCheck()
    {
        var numeric = Bind(new() { ["algorithmParams"] = ["""{"value":1}"""] });
        var text = Bind(new() { ["algorithmParams"] = ["""{"value":"1"}"""] });
        var aliasConflict = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>>
        {
            ["algorithmParams"] = ["""{"value":1}"""],
            ["algorithm_params"] = ["""{"value":"1"}"""],
        });

        numeric.ToCanonicalJson().Should().NotBe(text.ToCanonicalJson());
        numeric.CanonicalHash.Should().NotBe(text.CanonicalHash);
        aliasConflict.IsSuccess.Should().BeFalse();
        aliasConflict.Error!.Code.Should().Be("conflicting_parameter");
    }

    // protects=unreadable text is the caller's mistake; fails_when=a broken character escape ends in a server error
    // no_claim=what algorithm parameters mean.
    [UnitTest]
    public void TryBind_AlgorithmParamsWithBrokenCharacter_AreRefused()
    {
        IReadOnlyList<string> broken = ["""{"\ud800":1}"""];

        var single = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>> { ["algorithmParams"] = broken });
        var both = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>> { ["algorithmParams"] = broken, ["algorithm_params"] = broken });

        new[] { single, both }.Should().OnlyContain(static result => !result.IsSuccess && result.Error!.Code == "invalid_parameter");
    }

    [UnitTheory]
    [InlineData("color_formula")]
    [InlineData("unscale")]
    [InlineData("reproject")]
    public void TryBind_UnsupportedTiTilerParameter_ReturnsUnsupportedParameter(string parameter)
    {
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
    public void TryBind_InlineColormapBothTiTilerFormats_SortsAndPreservesIntervalBounds()
    {
        var dictOrderA = Bind(new() { ["colormap"] = ["""{"10":[255,0,0,255],"0":[0,0,0]}"""] });
        var dictOrderB = Bind(new() { ["colormap"] = ["""{"0":[0,0,0,255],"10":[255,0,0,255]}"""] });
        var narrowInterval = Bind(new() { ["colormap"] = ["""[[[0,5],[0,0,0,255]],[[5,10],[255,0,0,255]]]"""] });
        var wideInterval = Bind(new() { ["colormap"] = ["""[[[0,500],[0,0,0,255]],[[5,10],[255,0,0,255]]]"""] });

        dictOrderA.CanonicalHash.Should().Be(dictOrderB.CanonicalHash);
        narrowInterval.ColormapIntervals.Should().HaveCount(2);
        narrowInterval.ColormapIntervals![0].Max.Should().Be(5);
        narrowInterval.CanonicalHash.Should().NotBe(wideInterval.CanonicalHash);
    }

    [UnitTheory]
    [InlineData("[[]]")]
    [InlineData("[[[],[0,0,0]]]")]
    [InlineData("[[[1]]]")]
    [InlineData("[[[1],[0,0,0]]]")]
    [InlineData("[[[10,5],[0,0,0]]]")]
    [InlineData("""{"NaN":[0,0,0]}""")]
    [InlineData("""{"1e500":[0,0,0]}""")]
    public void TryBind_MalformedOrNonFiniteInlineColormap_ReturnsInvalidParameter(string rawColormap)
    {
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
        var ndvi = RasterExpression.Parse("(b4-b3)/(b4+b3)");
        var ndviValue = RasterExpressionEvaluator.EvaluatePixel(ndvi, (_, band) => band == 4 ? 0.8 : 0.2);
        ndviValue.Should().ContainSingle().Which.Should().BeApproximately(0.6, 1e-12);

        var multi = RasterExpression.Parse("2**3**2; where(b1>0, clip(b2,0,10), -1); abs(-5) + sqrt(9)");
        var outputs = RasterExpressionEvaluator.EvaluatePixel(multi, (_, band) => band == 1 ? 1 : 25);
        outputs.Should().Equal(512.0, 10.0, 8.0);
    }

    [UnitTest]
    public void EvaluatePixel_DivisionByZeroLogSqrtAndReversedClip_ReturnNaNMask()
    {
        var divZero = RasterExpressionEvaluator.EvaluatePixel(RasterExpression.Parse("b1/b2"), (_, b) => b == 1 ? 5 : 0);
        var badLog = RasterExpressionEvaluator.EvaluatePixel(RasterExpression.Parse("log(b1)"), (_, _) => 0);
        var badSqrt = RasterExpressionEvaluator.EvaluatePixel(RasterExpression.Parse("sqrt(b1)"), (_, _) => -1);
        var badClip = RasterExpressionEvaluator.EvaluatePixel(RasterExpression.Parse("clip(b1,10,0)"), (_, _) => 5);

        double.IsNaN(divZero[0]).Should().BeTrue();
        double.IsNaN(badLog[0]).Should().BeTrue();
        double.IsNaN(badSqrt[0]).Should().BeTrue();
        double.IsNaN(badClip[0]).Should().BeTrue();
    }

    [UnitTest]
    public void Parse_NonChainingComparisonAndAssetBand_BehaveAsSpecified()
    {
        var chained = () => RasterExpression.Parse("b1<b2<b3");
        chained.Should().Throw<RasterExpressionException>().Which.Code.Should().Be("expression_invalid");

        var assetExpr = RasterExpression.Parse("red_b1 + nir_b2");
        var value = RasterExpressionEvaluator.EvaluatePixel(assetExpr, (asset, band) => asset == "red" && band == 1 ? 3 : 7);
        value.Should().Equal(10.0);
    }

    [UnitTest]
    public void Parse_ExpressionLimits_ThrowWithPosition()
    {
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
        var rng = new Random(6911);
        var tokens = new[] { "b1", "b2", "b3", "1", "2.5", "pi", "+", "-", "*", "/", "**", "%", "<", "==", "&", "|", "~", "(", ")", ",", ";", "abs(", "where(", "clip(" };
        for (var i = 0; i < 1000; i++)
        {
            var len = rng.Next(1, 16);
            var input = string.Concat(Enumerable.Range(0, len).Select(_ => tokens[rng.Next(tokens.Length)]));
            try
            {
                var expression = RasterExpression.Parse(input);
                AssertExpressionWithinLimits(expression, input);
            }
            catch (RasterExpressionException)
            {
                // Expected for invalid generated strings.
            }
        }
    }

    private static void AssertExpressionWithinLimits(RasterExpression expression, string input)
    {
        expression.Outputs.Count.Should().BeInRange(
            1, RasterExpressionLimits.MaxOutputBands, "output band count must stay bounded for '{0}'", input);

        var walk = new AstWalk();
        foreach (var output in expression.Outputs)
        {
            walk.Visit(output, nestedDepth: 0);
        }

        walk.NodeCount.Should().BeLessThanOrEqualTo(
            RasterExpressionLimits.MaxNodes, "AST node count must stay bounded for '{0}'", input);
        walk.MaxNestedDepth.Should().BeLessThanOrEqualTo(
            RasterExpressionLimits.MaxDepth, "nesting depth must stay bounded for '{0}'", input);
        walk.DistinctBands.Count.Should().BeLessThanOrEqualTo(
            RasterExpressionLimits.MaxDistinctBands, "distinct band count must stay bounded for '{0}'", input);
    }

    private sealed class AstWalk
    {
        public int NodeCount { get; private set; }

        public int MaxNestedDepth { get; private set; }

        public HashSet<string> DistinctBands { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void Visit(RasterExpressionNode node, int nestedDepth)
        {
            NodeCount++;
            MaxNestedDepth = Math.Max(MaxNestedDepth, nestedDepth);
            VisitChildren(node, nestedDepth);
        }

        private void VisitChildren(RasterExpressionNode node, int nestedDepth)
        {
            switch (node)
            {
                case RasterLiteralNode:
                    break;
                case RasterBandNode band:
                    DistinctBands.Add($"b{band.Band}");
                    break;
                case RasterAssetBandNode assetBand:
                    DistinctBands.Add($"{assetBand.Asset}_b{assetBand.Band}");
                    break;
                case RasterUnaryNode unary:
                    Visit(unary.Operand, nestedDepth + 1);
                    break;
                case RasterBinaryNode binary:
                    Visit(binary.Left, nestedDepth);
                    var rightDepth = string.Equals(binary.Operator, "**", StringComparison.Ordinal)
                        ? nestedDepth + 1
                        : nestedDepth;
                    Visit(binary.Right, rightDepth);
                    break;
                case RasterCallNode call:
                    VisitArguments(call.Arguments, nestedDepth + 1);
                    break;
                default:
                    throw new InvalidOperationException($"Unhandled node type '{node.GetType().Name}'.");
            }
        }

        private void VisitArguments(IReadOnlyList<RasterExpressionNode> arguments, int nestedDepth)
        {
            foreach (var argument in arguments)
            {
                Visit(argument, nestedDepth);
            }
        }
    }

    private static RasterRenderSpec Bind(Dictionary<string, IReadOnlyList<string>> query)
    {
        var result = RasterRenderSpecQueryBinder.TryBind(query);
        result.IsSuccess.Should().BeTrue(result.Error?.Message);
        return result.Spec!;
    }
}
