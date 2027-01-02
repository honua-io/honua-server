// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

public partial class ExpressionEvaluatorTests
{
    public static TheoryData<object> FalsyNumericValues => new()
    {
        0,
        0L,
        (short)0,
        (byte)0,
        0f,
        0m,
        0.0,
        float.NaN,
        double.NaN
    };

    public static TheoryData<object> TruthyNumericValues => new()
    {
        1,
        -1,
        1L,
        -5L,
        (short)2,
        (byte)3,
        0.5f,
        1.25m,
        2.5
    };

    [UnitTheory]
    [MemberData(nameof(FalsyNumericValues))]
    public void Evaluate_FalsyNumericValues_AreFalsyAcrossLogicalOperators(object value)
    {
        var props = Props(("count", value));

        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["case", ["get", "count"], "truthy", "falsy"]"""), props, _noZoom)
            .Should().Be("falsy");
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["!", ["get", "count"]]"""), props, _noZoom)
            .Should().Be(true);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["all", ["get", "count"], true]"""), props, _noZoom)
            .Should().Be(false);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["any", ["get", "count"], false]"""), props, _noZoom)
            .Should().Be(false);
    }

    [UnitTheory]
    [MemberData(nameof(TruthyNumericValues))]
    public void Evaluate_TruthyNumericValues_AreTruthyAcrossLogicalOperators(object value)
    {
        var props = Props(("count", value));

        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["case", ["get", "count"], "truthy", "falsy"]"""), props, _noZoom)
            .Should().Be("truthy");
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["!", ["get", "count"]]"""), props, _noZoom)
            .Should().Be(false);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["all", ["get", "count"], true]"""), props, _noZoom)
            .Should().Be(true);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["any", ["get", "count"], false]"""), props, _noZoom)
            .Should().Be(true);
    }

    public static TheoryData<string, object?, double> NonComparableOrderedCases => new()
    {
        { "<", null, 1000.0 },
        { "<=", null, 0.0 },
        { ">", null, -1000.0 },
        { ">=", null, 0.0 },
        { "<", "N/A", 1000.0 },
        { "<=", "N/A", 0.0 },
        { ">", "N/A", -1000.0 },
        { ">=", "N/A", 0.0 },
        { "<", double.NaN, 1000.0 },
        { "<=", double.NaN, 1000.0 },
        { ">", double.NaN, -1000.0 },
        { ">=", double.NaN, -1000.0 },
        { "<=", float.NaN, 0.0 },
        { ">=", float.NaN, 0.0 },
        { "<=", "NaN", 0.0 },
        { ">=", "NaN", 0.0 }
    };

    [UnitTheory]
    [MemberData(nameof(NonComparableOrderedCases))]
    public void Evaluate_OrderedComparisons_WithNullNonNumericOrNaN_ReturnFalse(
        string op, object? value, double rhs)
    {
        var expr = MapLibreExpressionParser.Parse(
            $$"""["{{op}}", ["get", "population"], {{rhs.ToString(CultureInfo.InvariantCulture)}}]""");
        var props = Props(("population", value));

        ExpressionEvaluator.Evaluate(expr, props, _noZoom).Should().Be(false);
    }

    [UnitTest]
    public void Evaluate_OrderedComparisons_LargeIntegersAndDoubles_PreserveDoublePrecision()
    {
        var longProps = Props(("a", 16_777_216L), ("b", 16_777_217L));

        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["<", ["get", "a"], ["get", "b"]]"""), longProps, _noZoom)
            .Should().Be(true);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["<=", ["get", "a"], ["get", "b"]]"""), longProps, _noZoom)
            .Should().Be(true);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""[">", ["get", "b"], ["get", "a"]]"""), longProps, _noZoom)
            .Should().Be(true);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""[">=", ["get", "b"], ["get", "a"]]"""), longProps, _noZoom)
            .Should().Be(true);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["<=", ["get", "b"], ["get", "a"]]"""), longProps, _noZoom)
            .Should().Be(false);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""[">=", ["get", "a"], ["get", "b"]]"""), longProps, _noZoom)
            .Should().Be(false);

        var doubleProps = Props(("a", 100_000_000.0), ("b", 100_000_001.0));

        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["<", ["get", "a"], ["get", "b"]]"""), doubleProps, _noZoom)
            .Should().Be(true);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""[">", ["get", "b"], ["get", "a"]]"""), doubleProps, _noZoom)
            .Should().Be(true);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["<=", ["get", "b"], ["get", "a"]]"""), doubleProps, _noZoom)
            .Should().Be(false);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""[">=", ["get", "a"], ["get", "b"]]"""), doubleProps, _noZoom)
            .Should().Be(false);

        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["<=", 5, 5]"""), _emptyProps, _noZoom)
            .Should().Be(true);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""[">=", 5, 5]"""), _emptyProps, _noZoom)
            .Should().Be(true);
    }

    [UnitTheory]
    [InlineData(0.1f, 0.1)]
    [InlineData(0.7f, 0.7)]
    public void Evaluate_OrderedComparisons_BoxedFloatAtDecimalBoundary_MatchesEquality(float actual, double bound)
    {
        var props = Props(("v", actual));
        var literal = bound.ToString(CultureInfo.InvariantCulture);

        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse($$"""["==", ["get", "v"], {{literal}}]"""), props, _noZoom)
            .Should().Be(true);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse($$"""["<=", ["get", "v"], {{literal}}]"""), props, _noZoom)
            .Should().Be(true);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse($$"""[">=", ["get", "v"], {{literal}}]"""), props, _noZoom)
            .Should().Be(true);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse($$"""["<", ["get", "v"], {{literal}}]"""), props, _noZoom)
            .Should().Be(false);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse($$"""[">", ["get", "v"], {{literal}}]"""), props, _noZoom)
            .Should().Be(false);
    }

    [UnitTest]
    public void Evaluate_VariadicArithmetic_FoldsAllOperandsLeftToRight()
    {
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["+", 1, 2, 3]"""), _emptyProps, _noZoom)
            .Should().BeOfType<double>().Which.Should().Be(6.0);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["*", 2, 3, 4]"""), _emptyProps, _noZoom)
            .Should().BeOfType<double>().Which.Should().Be(24.0);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["-", 10, 3, 2]"""), _emptyProps, _noZoom)
            .Should().BeOfType<double>().Which.Should().Be(5.0);
        ExpressionEvaluator.Evaluate(MapLibreExpressionParser.Parse("""["/", 24, 2, 3]"""), _emptyProps, _noZoom)
            .Should().BeOfType<double>().Which.Should().Be(4.0);

        var props = Props(("a", 1.5), ("b", 2.5), ("c", 4.0));
        ExpressionEvaluator.Evaluate(
                MapLibreExpressionParser.Parse("""["+", ["get", "a"], ["get", "b"], ["get", "c"]]"""),
                props,
                _noZoom)
            .Should().BeOfType<double>().Which.Should().Be(8.0);
    }

    [UnitTest]
    public void SupportedOperators_MatchesEvaluatedOperatorsAndExcludesUnsupportedColorFunctions()
    {
        ExpressionEvaluator.SupportedOperators.Should().BeEquivalentTo(new[]
        {
            "get", "has", "zoom", "!", "case", "match", "step", "interpolate", "literal",
            "to-string", "to-number", "typeof", "concat", "downcase", "in", "index-of", "length", "slice",
            "==", "!=", "<", ">", "<=", ">=", "all", "any", "coalesce", "+", "-", "*", "/"
        });
        ExpressionEvaluator.SupportedOperators.Should().NotContain(new[] { "rgb", "rgba", "hsl", "let", "var" });
        ExpressionEvaluator.SupportedInterpolationTypes.Should().BeEquivalentTo(
            new[] { "linear", "exponential", "cubic-bezier" });
    }
}
