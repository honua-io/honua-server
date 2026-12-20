// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Geoprocessing.Execution.Expressions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class ExpressionParserEdgeCaseTests
{
    [UnitTheory]
    [InlineData("a < 5")]
    [InlineData("a <= 5")]
    [InlineData("a > 5")]
    [InlineData("a >= 5")]
    [InlineData("a < a")]
    [InlineData("a <= a")]
    [InlineData("a > a")]
    [InlineData("a >= a")]
    [InlineData("a == a")]
    public void Evaluate_NaNComparison_ReturnsFalse(string expression)
    {
        var context = new MapContext { ["a"] = double.NaN };

        ExpressionEngine.Evaluate(expression, context).Should().Be(false);
    }

    [UnitTest]
    public void Evaluate_ZeroTypedNumericFields_AreFalsy()
    {
        ExpressionEngine.Evaluate("i ? 1 : 0", new MapContext { ["i"] = 0 }).Should().Be(0d);
        ExpressionEngine.Evaluate("l ? 1 : 0", new MapContext { ["l"] = 0L }).Should().Be(0d);
        ExpressionEngine.Evaluate("s ? 1 : 0", new MapContext { ["s"] = (short)0 }).Should().Be(0d);
        ExpressionEngine.Evaluate("b ? 1 : 0", new MapContext { ["b"] = (byte)0 }).Should().Be(0d);
        ExpressionEngine.Evaluate("f ? 1 : 0", new MapContext { ["f"] = 0f }).Should().Be(0d);
        ExpressionEngine.Evaluate("m ? 1 : 0", new MapContext { ["m"] = 0m }).Should().Be(0d);
        ExpressionEngine.Evaluate("i ? 1 : 0", new MapContext { ["i"] = 1 }).Should().Be(1d);
        ExpressionEngine.Evaluate("m ? 1 : 0", new MapContext { ["m"] = 1m }).Should().Be(1d);
    }

    [UnitTheory]
    [InlineData("1e309")]
    [InlineData("-1e309")]
    [InlineData("1e9999")]
    public void Parse_OverflowingNumericLiteral_ThrowsParseException(string expression)
    {
        var act = () => ExpressionEngine.Parse(expression);

        act.Should().Throw<ExpressionParseException>().WithMessage("*finite*");
    }

    [UnitTheory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e309")]
    public void TryToNumber_NonFiniteStringLiteral_ReturnsFalse(string raw)
    {
        ExpressionValues.TryToNumber(raw, out _).Should().BeFalse();
    }

    private sealed class MapContext : IExpressionContext
    {
        private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

        public object? this[string key]
        {
            set => _values[key] = value;
        }

        public bool TryGetField(string name, out object? value) => _values.TryGetValue(name, out value);
    }
}
