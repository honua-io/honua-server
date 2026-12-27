// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class FeatureServerCalculateExpressionTests
{
    [UnitTest]
    public void TryInspectCalcExpression_FieldReference_ReportsSourceIdentifier()
    {
        var parsed = FeatureServerEndpoints.TryInspectCalcExpression(
            "secret || name",
            out var sources,
            out var error);

        parsed.Should().BeTrue();
        error.Should().BeNull();
        sources.Should().BeEquivalentTo(["secret", "name"]);
    }

    [UnitTest]
    public void TryInspectCalcExpression_FunctionAndKeywords_SkipsNonFields()
    {
        var parsed = FeatureServerEndpoints.TryInspectCalcExpression(
            "UPPER(secret) || NULL",
            out var sources,
            out var error);

        parsed.Should().BeTrue();
        error.Should().BeNull();
        sources.Should().Equal("secret");
    }

    [UnitTest]
    public void TryEvaluateCalcExpression_MixedCaseIdentifier_ReadsAttribute()
    {
        var attributes = new Dictionary<string, object?> { ["name"] = "Ada" };

        var parsed = FeatureServerEndpoints.TryEvaluateCalcExpression(
            "NAME || '_ok'",
            attributes,
            out var value,
            out var error);

        parsed.Should().BeTrue();
        error.Should().BeNull();
        value.Should().Be("Ada_ok");
    }

    [UnitTheory]
    [InlineData("UPPER(name)")]
    [InlineData("LOWER(name)")]
    [InlineData("TRIM(name)")]
    [InlineData("LENGTH(name)")]
    [InlineData("pop + 1")]
    [InlineData("pop - 1")]
    [InlineData("pop * 2")]
    [InlineData("pop / 2")]
    [InlineData("10 / pop")]
    [InlineData("pop % 2")]
    [InlineData("-pop")]
    public void TryEvaluateCalcExpression_NullOperand_YieldsNull(string expression)
    {
        var attributes = new Dictionary<string, object?> { ["name"] = null, ["pop"] = null };

        var parsed = FeatureServerEndpoints.TryEvaluateCalcExpression(
            expression,
            attributes,
            out var value,
            out var error);

        parsed.Should().BeTrue(error);
        error.Should().BeNull();
        value.Should().BeNull();
    }

    [UnitTheory]
    [InlineData(0.00001, "rate * 2", "0.00002")]
    [InlineData(1E+20, "rate + 1", "100000000000000000001")]
    [InlineData(-2.5E-07, "-rate", "0.00000025")]
    public void TryEvaluateCalcExpression_DoubleFormattedWithExponent_IsNumeric(double rate, string expression, string expected)
    {
        var attributes = new Dictionary<string, object?> { ["rate"] = rate };

        var parsed = FeatureServerEndpoints.TryEvaluateCalcExpression(
            expression,
            attributes,
            out var value,
            out var error);

        parsed.Should().BeTrue(error);
        value.Should().Be(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }

    [UnitTest]
    public void TryEvaluateCalcExpression_NullOperandWithCoalesce_UsesFallback()
    {
        var attributes = new Dictionary<string, object?> { ["pop"] = null };

        var parsed = FeatureServerEndpoints.TryEvaluateCalcExpression(
            "COALESCE(pop, 0) + 1",
            attributes,
            out var value,
            out var error);

        parsed.Should().BeTrue(error);
        value.Should().Be(1m);
    }

    [UnitTheory]
    [InlineData("name * 2")]
    [InlineData("name * pop")]
    [InlineData("pop * name")]
    [InlineData("-name")]
    public void TryEvaluateCalcExpression_NonNumericOperand_StillFails(string expression)
    {
        var attributes = new Dictionary<string, object?> { ["name"] = "abc", ["pop"] = null };

        var parsed = FeatureServerEndpoints.TryEvaluateCalcExpression(
            expression,
            attributes,
            out _,
            out var error);

        parsed.Should().BeFalse();
        error.Should().Contain("numeric value");
    }

    [UnitTheory]
    [InlineData("79228162514264337593543950335 + 1")]
    [InlineData("-79228162514264337593543950335 - 1")]
    [InlineData("79228162514264337593543950335 * 2")]
    [InlineData("big * big")]
    [InlineData("big / 0.5")]
    public void TryEvaluateCalcExpression_NumericOverflow_ReturnsExpressionError(string expression)
    {
        var attributes = new Dictionary<string, object?> { ["big"] = 79228162514264337593543950335m };

        var parsed = FeatureServerEndpoints.TryEvaluateCalcExpression(
            expression,
            attributes,
            out var value,
            out var error);

        parsed.Should().BeFalse();
        value.Should().BeNull();
        error.Should().Contain("numeric range");
    }

    [UnitTheory]
    [InlineData(2, 1)]
    [InlineData(3, -1)]
    public void CalcExpression_RepeatedUnaryMinus_FoldsWithoutNesting(int count, int expected)
    {
        var expression = new string('-', count) + "1";

        var parsed = FeatureServerEndpoints.TryEvaluateCalcExpression(
            expression, new Dictionary<string, object?>(), out var value, out var error);

        parsed.Should().BeTrue(error);
        value.Should().Be((decimal)expected);
    }

    [UnitTest]
    public void CalcExpression_NestingWithinLimit_StillEvaluates()
    {
        var expression = new string('(', 2) + "1 + 1" + new string(')', 2);

        var parsed = FeatureServerEndpoints.TryEvaluateCalcExpression(
            expression, new Dictionary<string, object?>(), out var value, out var error);

        parsed.Should().BeTrue(error);
        value.Should().Be(2m);
    }

    [UnitTest]
    public void CalcExpression_FlatExpression_Evaluates()
    {
        var expression = string.Join(" + ", Enumerable.Repeat("1", 5));

        var parsed = FeatureServerEndpoints.TryEvaluateCalcExpression(
            expression, new Dictionary<string, object?>(), out var value, out var error);

        parsed.Should().BeTrue(error);
        value.Should().Be(5m);
    }

    [UnitTest]
    public void CalcExpression_ExceedingMaxExpressionLength_IsRejected()
    {
        var expression = string.Join(" || ", Enumerable.Repeat("'AAAAAAAAAA'", 5_000));

        var validated = FeatureServerEndpoints.TryInspectCalcExpression(
            expression, out _, out var validationError);
        var evaluated = FeatureServerEndpoints.TryEvaluateCalcExpression(
            expression, new Dictionary<string, object?>(), out var value, out var evalError);

        validated.Should().BeFalse();
        validationError.Should().Contain("maximum length");
        evaluated.Should().BeFalse();
        value.Should().BeNull();
        evalError.Should().Contain("maximum length");
    }

    [UnitTest]
    public void CalcExpression_ConcatExceedingMaxFunctionArguments_IsRejected()
    {
        var expression = "CONCAT(" + string.Join(", ", Enumerable.Repeat("'a'", 257)) + ")";

        var validated = FeatureServerEndpoints.TryInspectCalcExpression(
            expression, out _, out var validationError);
        var evaluated = FeatureServerEndpoints.TryEvaluateCalcExpression(
            expression, new Dictionary<string, object?>(), out var value, out var evalError);

        validated.Should().BeFalse();
        validationError.Should().Contain("maximum of 256 arguments");
        evaluated.Should().BeFalse();
        value.Should().BeNull();
        evalError.Should().Contain("maximum of 256 arguments");
    }

    [UnitTest]
    public void CalcExpression_ConcatAndPipeExceedingMaxOutputLength_AreRejectedWithoutValidationAllocation()
    {
        var attributes = new Dictionary<string, object?> { ["chunk"] = new string('x', 10_000) };
        var pipeExpression = string.Join(" || ", Enumerable.Repeat("chunk", 7));
        var concatExpression = "CONCAT(" + string.Join(", ", Enumerable.Repeat("chunk", 7)) + ")";

        FeatureServerEndpoints.TryInspectCalcExpression(pipeExpression, out var pipeSources, out var pipeValError)
            .Should().BeTrue(pipeValError);
        pipeSources.Should().Equal("chunk");

        FeatureServerEndpoints.TryInspectCalcExpression(concatExpression, out var concatSources, out var concatValError)
            .Should().BeTrue(concatValError);
        concatSources.Should().Equal("chunk");

        FeatureServerEndpoints.TryEvaluateCalcExpression(pipeExpression, attributes, out var pipeValue, out var pipeError)
            .Should().BeFalse();
        pipeValue.Should().BeNull();
        pipeError.Should().Contain("maximum length");

        FeatureServerEndpoints.TryEvaluateCalcExpression(concatExpression, attributes, out var concatValue, out var concatError)
            .Should().BeFalse();
        concatValue.Should().BeNull();
        concatError.Should().Contain("maximum length");
    }

    [UnitTest]
    public void CalcExpression_OversizedSingleOperandWithPipe_IsRejected()
    {
        var attributes = new Dictionary<string, object?> { ["chunk"] = new string('x', 70_000) };

        FeatureServerEndpoints.TryEvaluateCalcExpression("chunk || ''", attributes, out var value, out var error)
            .Should().BeFalse();
        value.Should().BeNull();
        error.Should().Contain("maximum length");
    }

    [UnitTest]
    public void CalcExpression_ValidPipeAndConcat_PreserveOutputAndValidationBehavior()
    {
        var pipeExpression = string.Join(" || ", Enumerable.Repeat("'x'", 100));
        var attributes = new Dictionary<string, object?> { ["a"] = "hi", ["b"] = null, ["c"] = "!" };

        FeatureServerEndpoints.TryEvaluateCalcExpression(pipeExpression, attributes, out var pipeValue, out var pipeError)
            .Should().BeTrue(pipeError);
        pipeValue.Should().Be(new string('x', 100));

        FeatureServerEndpoints.TryEvaluateCalcExpression("a || b || c", attributes, out var mixedPipe, out var mixedError)
            .Should().BeTrue(mixedError);
        mixedPipe.Should().Be("hi!");

        FeatureServerEndpoints.TryEvaluateCalcExpression("CONCAT(a, b, c)", attributes, out var concatValue, out var concatError)
            .Should().BeTrue(concatError);
        concatValue.Should().Be("hi!");

        FeatureServerEndpoints.TryInspectCalcExpression("UPPER('a' || 'b')", out _, out var upperError)
            .Should().BeTrue(upperError);
    }
}
