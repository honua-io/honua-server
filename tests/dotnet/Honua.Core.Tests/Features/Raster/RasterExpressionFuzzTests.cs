// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Core.Tests.Features.Raster;

public sealed class RasterExpressionFuzzTests
{
    private const int SlowInfixIterations = 10_000;
    private const int FastSmokeIterations = 500;
    private static readonly TimeSpan MaxParseBudget = TimeSpan.FromMilliseconds(50);

    private static readonly string[] BinaryOps = ["+", "-", "*", "/", "**", "%", "<", "<=", ">", ">=", "==", "!=", "&", "|"];
    private static readonly string[] UnaryFunctions = ["abs", "sqrt", "log", "log10", "exp", "sin", "cos", "tan", "arcsin", "arccos", "arctan", "floor", "ceil", "round"];
    private static readonly string[] BinaryFunctions = ["min", "max", "arctan2"];
    private static readonly string[] JsonBinaryOps = ["+", "-", "*", "/", "^", "%", "<", "<=", ">", ">=", "==", "!=", "all", "any", "min", "max", "arctan2"];
    private static readonly string[] JsonUnaryOps = ["-", "!", "abs", "sqrt", "ln", "log10", "exp", "sin", "cos", "tan", "asin", "acos", "atan", "floor", "ceil", "round"];

    // protects=bounded infix parser handles 10,000 grammar-aware inputs with only RasterExpressionException and <=50ms each; fails_when=any input
    // throws an unexpected exception, exceeds AST limits, or breaches 50ms; no_claim=pixel evaluation throughput over full tiles.
    [Fact]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Slow")]
    public void Parse_TenThousandGrammarAwareInfixInputs_StayBoundedAndWithinFiftyMilliseconds()
        => RunInfixFuzzCampaign(seed: 6911, iterations: SlowInfixIterations);

    // protects=fast CI always exercises grammar-aware infix and JSON expression fuzzing; fails_when=an unexpected exception,
    // missing position/pointer, limit bypass, or >50ms parse occurs; no_claim=the full 10,000-input slow tier campaign.
    [UnitTest]
    public void ParseAndParseJson_GrammarAwareSmokeInputs_StayBoundedAndWithinBudget()
    {
        RunInfixFuzzCampaign(seed: 691101, iterations: FastSmokeIterations);
        RunJsonFuzzCampaign(seed: 691102, iterations: FastSmokeIterations);
    }

    // protects=JSON expression limits report expression_invalid with a JSON pointer; fails_when=size, node count,
    // depth, band count, or output band limits pass or lose their pointer; no_claim=infix limits covered elsewhere.
    [UnitTest]
    public void ParseJson_ExpressionLimits_ThrowWithJsonPointer()
    {
        var tooLarge = "[" + string.Join(',', Enumerable.Repeat("[\"band\",1]", 800)) + "]";
        var tooManyOutputs = "[[\"band\",1],[\"band\",2],[\"band\",3],[\"band\",4],[\"band\",5]]";
        var tooDeep = BuildDeepJson(depth: 17);
        var tooManyBands = BuildJsonBandSum(bandCount: 17);
        var tooManyNodes = BuildJsonLiteralSum(literalCount: 65);

        foreach (var json in new[] { tooLarge, tooManyOutputs, tooDeep, tooManyBands, tooManyNodes })
        {
            var act = () => RasterExpression.ParseJson(json);
            var ex = act.Should().Throw<RasterExpressionException>().Which;
            ex.Code.Should().Be(RasterRenderErrorCodes.ExpressionInvalid);
            ex.JsonPointer.Should().NotBeNull();
        }
    }

    // protects=legacy RasterBandArithmetic enum lowers to the same canonical AST as infix band math; fails_when=NDVI,
    // NDWI, or SAVI diverge in AST hash or evaluated pixel values; no_claim=PostGIS SQL generation.
    [UnitTheory]
    [InlineData(RasterBandArithmeticMethod.Ndvi, "4,3", "(b4-b3)/(b4+b3)")]
    [InlineData(RasterBandArithmeticMethod.Ndwi, "2,4", "(b2-b4)/(b2+b4)")]
    [InlineData(RasterBandArithmeticMethod.Savi, "4,3", "((b4-b3)*1.5)/(b4+b3+0.5)")]
    public void BandArithmetic_ToRasterExpression_MatchesInfixCanonicalAstAndEvaluation(
        RasterBandArithmeticMethod method,
        string bandPair,
        string expectedInfix)
    {
        var parts = bandPair.Split(',');
        var lowered = new RasterBandArithmetic
        {
            Method = method,
            InfraredBand = int.Parse(parts[0], CultureInfo.InvariantCulture),
            VisibleBand = int.Parse(parts[1], CultureInfo.InvariantCulture),
        }.ToRasterExpression();
        var parsed = RasterExpression.Parse(expectedInfix);

        var loweredSpec = new RasterRenderSpec { IsDefault = false, Expression = lowered };
        var parsedSpec = new RasterRenderSpec { IsDefault = false, Expression = parsed };
        loweredSpec.CanonicalHash.Should().Be(parsedSpec.CanonicalHash);

        var actual = RasterExpressionEvaluator.EvaluatePixel(lowered, (_, b) => b * 100.0);
        var expected = RasterExpressionEvaluator.EvaluatePixel(parsed, (_, b) => b * 100.0);
        actual.Should().Equal(expected);
    }

    // protects=invalid band ordinals on RasterBandArithmetic fail explicitly during AST lowering; fails_when=non-positive
    // band indices produce an invalid band node; no_claim=upper band count bounds against a specific raster.
    [UnitTheory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(-2, 3)]
    public void BandArithmetic_ToRasterExpression_NonPositiveBands_ThrowArgumentOutOfRange(int infrared, int visible)
    {
        var arithmetic = new RasterBandArithmetic
        {
            Method = RasterBandArithmeticMethod.Ndvi,
            InfraredBand = infrared,
            VisibleBand = visible,
        };

        var act = () => arithmetic.ToRasterExpression();

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static (RasterExpression Expression, TimeSpan Elapsed) ParseTimed(Func<RasterExpression> parse)
    {
        var start = Stopwatch.GetTimestamp();
        var expression = parse();
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (elapsed <= MaxParseBudget)
        {
            return (expression, elapsed);
        }

        // Re-measure once so a single GC or scheduler pause on a busy CI runner does not flake.
        var retryStart = Stopwatch.GetTimestamp();
        expression = parse();
        return (expression, Stopwatch.GetElapsedTime(retryStart));
    }

    private static TimeSpan MeasureErrorRetry(TimeSpan initialElapsed, Action parse)
    {
        if (initialElapsed <= MaxParseBudget)
        {
            return initialElapsed;
        }

        var retryStart = Stopwatch.GetTimestamp();
        try
        {
            parse();
        }
        catch (RasterExpressionException)
        {
            return Stopwatch.GetElapsedTime(retryStart);
        }

        return initialElapsed;
    }

    private static void RunInfixFuzzCampaign(int seed, int iterations)
    {
        _ = RasterExpression.Parse("(b4-b3)/(b4+b3)");

        var rng = new Random(seed);
        for (var i = 0; i < iterations; i++)
        {
            var input = GenerateGrammarAwareInfix(rng, i);
            var start = Stopwatch.GetTimestamp();
            try
            {
                var (expression, elapsed) = ParseTimed(() => RasterExpression.Parse(input));
                elapsed.Should().BeLessThanOrEqualTo(MaxParseBudget, "parse exceeded 50ms for '{0}'", input);
                AssertAstLimits(expression, input);
                _ = RasterExpressionEvaluator.EvaluatePixel(expression, (_, band) => (band % 5) - 1.5);
            }
            catch (RasterExpressionException ex)
            {
                var elapsed = MeasureErrorRetry(Stopwatch.GetElapsedTime(start), () => _ = RasterExpression.Parse(input));
                elapsed.Should().BeLessThanOrEqualTo(MaxParseBudget, "error parse exceeded 50ms for '{0}'", input);
                ex.Code.Should().Be(RasterRenderErrorCodes.ExpressionInvalid);
                ex.Position.Should().NotBeNull("infix parse failure must report character position for '{0}'", input);
            }
        }
    }

    private static void RunJsonFuzzCampaign(int seed, int iterations)
    {
        _ = RasterExpression.ParseJson("""["/",["-",["band",4],["band",3]],["+",["band",4],["band",3]]]""");

        var rng = new Random(seed);
        for (var i = 0; i < iterations; i++)
        {
            var json = GenerateGrammarAwareJson(rng, i);
            var start = Stopwatch.GetTimestamp();
            try
            {
                var (expression, elapsed) = ParseTimed(() => RasterExpression.ParseJson(json));
                elapsed.Should().BeLessThanOrEqualTo(MaxParseBudget, "JSON parse exceeded 50ms for '{0}'", json);
                AssertAstLimits(expression, json);
                _ = RasterExpressionEvaluator.EvaluatePixel(expression, (_, band) => (band % 5) - 1.5);
            }
            catch (RasterExpressionException ex)
            {
                var elapsed = MeasureErrorRetry(Stopwatch.GetElapsedTime(start), () => _ = RasterExpression.ParseJson(json));
                elapsed.Should().BeLessThanOrEqualTo(MaxParseBudget, "JSON error parse exceeded 50ms for '{0}'", json);
                ex.Code.Should().Be(RasterRenderErrorCodes.ExpressionInvalid);
                ex.JsonPointer.Should().NotBeNull("JSON parse failure must report JSON pointer for '{0}'", json);
            }
        }
    }

    private static string GenerateGrammarAwareInfix(Random rng, int index)
    {
        if (index % 25 == 0)
        {
            return GenerateAdversarialInfix(rng);
        }

        var outputCount = rng.Next(1, 6);
        var parts = new string[outputCount];
        for (var i = 0; i < outputCount; i++)
        {
            parts[i] = BuildInfixExpr(rng, depth: 0, maxDepth: rng.Next(1, 6));
        }

        var candidate = string.Join(rng.Next(2) == 0 ? ";" : " ; ", parts);
        return rng.Next(4) == 0 ? MutateInfix(rng, candidate) : candidate;
    }

    private static string GenerateAdversarialInfix(Random rng) => rng.Next(6) switch
    {
        0 => new string('(', rng.Next(15, 22)) + "b1" + new string(')', rng.Next(15, 22)),
        1 => string.Join('+', Enumerable.Range(1, rng.Next(16, 20)).Select(static i => $"b{i}")),
        2 => string.Join('+', Enumerable.Repeat("1", rng.Next(60, 72))),
        3 => new string('1', rng.Next(510, 520)),
        4 => "b1<b2<b3",
        _ => "b1;b2;b3;b4;b5",
    };

    private static string BuildInfixExpr(Random rng, int depth, int maxDepth)
    {
        if (depth >= maxDepth)
        {
            return BuildInfixAtom(rng);
        }

        return rng.Next(6) switch
        {
            0 => BuildInfixAtom(rng),
            1 => $"({BuildInfixExpr(rng, depth + 1, maxDepth)})",
            2 => $"{(rng.Next(2) == 0 ? "-" : "~")}{BuildInfixExpr(rng, depth + 1, maxDepth)}",
            3 => $"{BuildInfixExpr(rng, depth + 1, maxDepth)}{BinaryOps[rng.Next(BinaryOps.Length)]}{BuildInfixExpr(rng, depth + 1, maxDepth)}",
            4 => $"{UnaryFunctions[rng.Next(UnaryFunctions.Length)]}({BuildInfixExpr(rng, depth + 1, maxDepth)})",
            _ => BuildMultiArgCall(rng, depth + 1, maxDepth),
        };
    }

    private static string BuildMultiArgCall(Random rng, int depth, int maxDepth) => rng.Next(3) switch
    {
        0 => $"{BinaryFunctions[rng.Next(BinaryFunctions.Length)]}({BuildInfixExpr(rng, depth, maxDepth)},{BuildInfixExpr(rng, depth, maxDepth)})",
        1 => $"clip({BuildInfixExpr(rng, depth, maxDepth)},0,10)",
        _ => $"where({BuildInfixExpr(rng, depth, maxDepth)}>0,{BuildInfixExpr(rng, depth, maxDepth)},{BuildInfixExpr(rng, depth, maxDepth)})",
    };

    private static string BuildInfixAtom(Random rng) => rng.Next(7) switch
    {
        0 or 1 or 2 => $"b{rng.Next(1, 20).ToString(CultureInfo.InvariantCulture)}",
        3 => $"nir_b{rng.Next(1, 5).ToString(CultureInfo.InvariantCulture)}",
        4 => (rng.NextDouble() * 100.0).ToString("G4", CultureInfo.InvariantCulture),
        5 => rng.Next(2) == 0 ? "pi" : "e",
        _ => "0",
    };

    private static string MutateInfix(Random rng, string text)
    {
        if (text.Length == 0)
        {
            return text;
        }

        var pos = rng.Next(text.Length);
        return rng.Next(5) switch
        {
            0 => text.Insert(pos, "("),
            1 => text.Insert(pos, "+*"),
            2 => text.Remove(pos, 1),
            3 => text.Insert(pos, "unknownFn("),
            _ => text + "<b2<b3",
        };
    }

    private static string GenerateGrammarAwareJson(Random rng, int index)
    {
        if (index % 10 == 0)
        {
            return rng.Next(5) switch
            {
                0 => BuildDeepJson(rng.Next(15, 20)),
                1 => BuildJsonBandSum(rng.Next(16, 19)),
                2 => BuildJsonLiteralSum(rng.Next(62, 68)),
                3 => """["case",["band",1],1]""",
                _ => """["badOp",["band",1]]""",
            };
        }

        var expr = BuildJsonNode(rng, depth: 0, maxDepth: rng.Next(1, 5));
        return rng.Next(6) == 0 ? expr[..Math.Max(1, expr.Length / 2)] : expr;
    }

    private static string BuildJsonNode(Random rng, int depth, int maxDepth)
    {
        if (depth >= maxDepth)
        {
            return BuildJsonAtom(rng);
        }

        return rng.Next(5) switch
        {
            0 => BuildJsonAtom(rng),
            1 => $"[\"{JsonUnaryOps[rng.Next(JsonUnaryOps.Length)]}\",{BuildJsonNode(rng, depth + 1, maxDepth)}]",
            2 => $"[\"{JsonBinaryOps[rng.Next(JsonBinaryOps.Length)]}\",{BuildJsonNode(rng, depth + 1, maxDepth)},{BuildJsonNode(rng, depth + 1, maxDepth)}]",
            3 => $"[\"clip\",{BuildJsonNode(rng, depth + 1, maxDepth)},0,1]",
            _ => $"[\"case\",[\">\",{BuildJsonNode(rng, depth + 1, maxDepth)},0],{BuildJsonNode(rng, depth + 1, maxDepth)},0]",
        };
    }

    private static string BuildJsonAtom(Random rng) => rng.Next(5) switch
    {
        0 or 1 => $"[\"band\",{rng.Next(1, 18).ToString(CultureInfo.InvariantCulture)}]",
        2 => $"[\"asset\",\"red\",{rng.Next(1, 4).ToString(CultureInfo.InvariantCulture)}]",
        3 => (rng.NextDouble() * 50.0).ToString("G4", CultureInfo.InvariantCulture),
        _ => "[\"pi\"]",
    };

    private static string BuildDeepJson(int depth)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < depth; i++)
        {
            sb.Append("[\"abs\",");
        }

        sb.Append("[\"band\",1]");
        sb.Append(']', depth);
        return sb.ToString();
    }

    private static string BuildJsonBandSum(int bandCount)
        => "[\"+\"," + string.Join(',', Enumerable.Range(1, bandCount).Select(static i => $"[\"band\",{i}]")) + "]";

    private static string BuildJsonLiteralSum(int literalCount)
        => "[\"+\"," + string.Join(',', Enumerable.Repeat("1", literalCount)) + "]";

    private static void AssertAstLimits(RasterExpression expression, string input)
    {
        expression.Outputs.Count.Should().BeInRange(1, RasterExpressionLimits.MaxOutputBands, "output bands for '{0}'", input);
        var counter = new AstLimitChecker();
        foreach (var output in expression.Outputs)
        {
            counter.Visit(output, depth: 0);
        }

        counter.Nodes.Should().BeLessThanOrEqualTo(RasterExpressionLimits.MaxNodes, "nodes for '{0}'", input);
        counter.MaxDepth.Should().BeLessThanOrEqualTo(RasterExpressionLimits.MaxDepth, "depth for '{0}'", input);
        counter.Bands.Count.Should().BeLessThanOrEqualTo(RasterExpressionLimits.MaxDistinctBands, "bands for '{0}'", input);
    }

    private sealed class AstLimitChecker
    {
        public int Nodes { get; private set; }
        public int MaxDepth { get; private set; }
        public HashSet<string> Bands { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void Visit(RasterExpressionNode node, int depth)
        {
            Nodes++;
            MaxDepth = Math.Max(MaxDepth, depth);
            switch (node)
            {
                case RasterBandNode band:
                    Bands.Add($"b{band.Band}");
                    break;
                case RasterAssetBandNode asset:
                    Bands.Add($"{asset.Asset}_b{asset.Band}");
                    break;
                case RasterUnaryNode unary:
                    Visit(unary.Operand, depth + 1);
                    break;
                case RasterBinaryNode binary:
                    Visit(binary.Left, depth);
                    Visit(binary.Right, binary.Operator == "**" ? depth + 1 : depth);
                    break;
                case RasterCallNode call:
                    foreach (var arg in call.Arguments)
                    {
                        Visit(arg, depth + 1);
                    }
                    break;
            }
        }
    }
}
