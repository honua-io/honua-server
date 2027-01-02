// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AttributeRules;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.AttributeRules;

public sealed class AttributeRuleExactArithmeticTests
{
    [UnitTheory]
    [InlineData("$feature.price - $feature.discount == 0.15", AttributeRuleExpressionStatus.Satisfied)]
    [InlineData("$feature.price - $feature.discount <= 0.15", AttributeRuleExpressionStatus.Satisfied)]
    [InlineData("$feature.price - $feature.discount > 0.15", AttributeRuleExpressionStatus.Violated)]
    [InlineData("$feature.tiny > 0", AttributeRuleExpressionStatus.Satisfied)]
    [InlineData("$feature.tiny * 1 > 0", AttributeRuleExpressionStatus.Satisfied)]
    [InlineData("$feature.huge * 10 > $feature.huge", AttributeRuleExpressionStatus.Satisfied)]
    [InlineData("-0 == 0", AttributeRuleExpressionStatus.Satisfied)]
    public void Evaluate_ConstraintOnDecimalText_UsesExactArithmetic(string expression, AttributeRuleExpressionStatus expected)
        => AttributeRuleExpression.Evaluate(expression, StoredValues(), expectBoolean: true).Status.Should().Be(expected);

    [UnitTheory]
    [InlineData("$feature.left + $feature.right == $feature.binarySum")]
    [InlineData("$feature.left * 1 == $feature.left")]
    [InlineData("$feature.single * 1 == $feature.single")]
    [InlineData("10 / 3 == $feature.binaryThird")]
    public void Evaluate_ConstraintOnBinaryFields_KeepsBinaryArithmetic(string expression)
        => AttributeRuleExpression.Evaluate(expression, StoredValues(), expectBoolean: true)
            .Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);

    [UnitTheory]
    [InlineData("return 5.0;", 5d)]
    [InlineData("1.50 * 2", 3d)]
    [InlineData("1 / 8", 0.125d)]
    [InlineData("10 / 3", 10d / 3d)]
    [InlineData("0.0000000000000001 * 0.0000000000000003", 3e-32d)]
    [InlineData("Round(2.345, 2)", 2.35d)]
    [InlineData("Text(2.50)", "2.5")]
    [InlineData("Text(10 / 4)", "2.5")]
    [InlineData("Concatenate('v', 1.0)", "v1")]
    public void Evaluate_ComputedNumber_KeepsDoubleResultAndText(string expression, object expected)
        => AttributeRuleExpression.Evaluate(expression, StoredValues(), expectBoolean: false).Value.Should().Be(expected);

    [UnitTest]
    public void Evaluate_DivisionByExactZeroDifference_IsAnEvaluationError()
        => AttributeRuleExpression.Evaluate(
                "1 / ($feature.price - $feature.price)", StoredValues(), expectBoolean: false)
            .Status.Should().Be(AttributeRuleExpressionStatus.EvaluationError);

    private static Dictionary<string, object?> StoredValues() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["price"] = "100.10",
        ["discount"] = "99.95",
        ["tiny"] = "1e-40",
        ["huge"] = decimal.MaxValue,
        ["left"] = 0.1d,
        ["right"] = 0.2d,
        ["binarySum"] = 0.1d + 0.2d,
        ["binaryThird"] = 10d / 3d,
        ["single"] = 1.1f,
    };
}
