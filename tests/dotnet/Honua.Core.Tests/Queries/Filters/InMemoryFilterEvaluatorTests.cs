// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Queries.Filters;

public sealed class InMemoryFilterEvaluatorTests
{
    [UnitTest]
    public void ExceedsMaxDepth_LeftDeepChainFarBeyondLimit_ReturnsTrue()
    {
        // The measurement stops descending once the streaming limit is passed, so its
        // cost does not grow with the depth of the chain it is handed.
        FilterExpression expression = new Literal(true, LiteralType.Boolean);
        for (var i = 0; i < 5_000; i++)
        {
            expression = new BinaryExpression(expression, BinaryOperator.And, new Literal(true, LiteralType.Boolean));
        }

        InMemoryFilterEvaluator.ExceedsMaxDepth(expression).Should().BeTrue();
    }

    [UnitTest]
    public void TryValidateStreamingExpression_FunctionCall_ReturnsFalse()
    {
        var expression = new BinaryExpression(
            new FunctionCall("UPPER", [new PropertyReference("name")]),
            BinaryOperator.Equal,
            new Literal("ALICE", LiteralType.Text));

        var result = InMemoryFilterEvaluator.TryValidateStreamingExpression(expression, out var error);

        result.Should().BeFalse();
        error.Should().Contain("function calls");
    }

    [UnitTest]
    public void TryValidateStreamingExpression_NullBooleanShapes_ReturnTrue()
    {
        FilterExpression[] expressions =
        [
            new Literal(null, LiteralType.Null),
            new UnaryExpression(UnaryOperator.Not, new Literal(null, LiteralType.Null)),
            new BinaryExpression(
                new Literal(null, LiteralType.Null),
                BinaryOperator.Or,
                new Literal(true, LiteralType.Boolean))
        ];

        foreach (var expression in expressions)
        {
            InMemoryFilterEvaluator.TryValidateStreamingExpression(expression, out var error)
                .Should().BeTrue(error);
        }
    }

    [UnitTest]
    public void Evaluate_UnsupportedExpression_ReturnsFalse()
    {
        var expression = new BinaryExpression(
            new FunctionCall("UPPER", [new PropertyReference("name")]),
            BinaryOperator.Equal,
            new Literal("ALICE", LiteralType.Text));

        var properties = CreateProperties("""{"name":"alice"}""");

        InMemoryFilterEvaluator.Evaluate(expression, properties).Should().BeFalse();
    }

    [UnitTest]
    public void Evaluate_NotInWithMissingProperty_ReturnsFalse()
    {
        var expression = new BinaryExpression(
            new PropertyReference("status"),
            BinaryOperator.NotIn,
            new ValueList([new Literal("active", LiteralType.Text)]));

        InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("{}")).Should().BeFalse();
    }

    [UnitTest]
    public void Evaluate_StringEquality_IsCaseSensitive()
    {
        var expression = new BinaryExpression(
            new PropertyReference("name"),
            BinaryOperator.Equal,
            new Literal("ALPHA", LiteralType.Text));

        InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("""{"name":"alpha"}""")).Should().BeFalse();
    }

    [UnitTest]
    public void Evaluate_Like_IsCaseSensitive()
    {
        var expression = new BinaryExpression(
            new PropertyReference("name"),
            BinaryOperator.Like,
            new Literal("ALP%", LiteralType.Text));

        InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("""{"name":"alpha"}""")).Should().BeFalse();
    }

    [UnitTest]
    public void Evaluate_Like_MatchesABoundedWildcard()
    {
        var expression = new BinaryExpression(
            new PropertyReference("name"),
            BinaryOperator.Like,
            new Literal("%secret%", LiteralType.Text));

        InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("""{"name":"top-secret"}""")).Should().BeTrue();
    }

    [UnitTest]
    public void Evaluate_Like_RefusesTooManyWildcardsWithoutEchoingThePattern()
    {
        const string marker = "saved-like-marker";
        var expression = new BinaryExpression(
            new PropertyReference("name"),
            BinaryOperator.Like,
            new Literal(marker + new string('%', 33), LiteralType.Text));

        var error = Assert.Throws<UnevaluableLikePatternException>(() =>
            InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("""{"name":"eeee"}""")));

        error.ToString().Should().NotContain(marker);
    }

    [UnitTest]
    public void Evaluate_NotLike_RefusesTooManyWildcardsInsteadOfInverting()
    {
        var expression = new BinaryExpression(
            new PropertyReference("name"),
            BinaryOperator.NotLike,
            new Literal(new string('_', 33), LiteralType.Text));

        var act = () => InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("""{"name":"eeee"}"""));

        act.Should().Throw<UnevaluableLikePatternException>();
    }

    [UnitTest]
    public void Evaluate_BigIntegerEquality_PreservesPrecision()
    {
        const long objectId = 9_007_199_254_740_993L;
        var expression = new BinaryExpression(
            new PropertyReference("objectid"),
            BinaryOperator.Equal,
            new Literal(objectId, LiteralType.Number));

        var properties = CreateProperties($$"""{"objectid":{{objectId}}}""");

        InMemoryFilterEvaluator.Evaluate(expression, properties).Should().BeTrue();
    }

    [UnitTest]
    public void Evaluate_BigIntegerMismatch_DoesNotCollapseToDoublePrecision()
    {
        const long propertyValue = 9_007_199_254_740_993L;
        const long literalValue = 9_007_199_254_740_992L;
        var expression = new BinaryExpression(
            new PropertyReference("objectid"),
            BinaryOperator.Equal,
            new Literal(literalValue, LiteralType.Number));

        var properties = CreateProperties($$"""{"objectid":{{propertyValue}}}""");

        InMemoryFilterEvaluator.Evaluate(expression, properties).Should().BeFalse();
    }

    [UnitTest]
    public void Evaluate_NotUnknown_ReturnsFalse()
    {
        var expression = new UnaryExpression(
            UnaryOperator.Not,
            new Literal(null, LiteralType.Null));

        InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("{}")).Should().BeFalse();
    }

    [UnitTest]
    public void Evaluate_NotUnknownAndTrue_ReturnsFalse()
    {
        var expression = new UnaryExpression(
            UnaryOperator.Not,
            new BinaryExpression(
                new Literal(null, LiteralType.Null),
                BinaryOperator.And,
                new Literal(true, LiteralType.Boolean)));

        InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("{}")).Should().BeFalse();
    }

    [UnitTest]
    public void Evaluate_NotUnknownOrFalse_ReturnsFalse()
    {
        var expression = new UnaryExpression(
            UnaryOperator.Not,
            new BinaryExpression(
                new Literal(null, LiteralType.Null),
                BinaryOperator.Or,
                new Literal(false, LiteralType.Boolean)));

        InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("{}")).Should().BeFalse();
    }

    [UnitTest]
    public void Evaluate_NotInWithNullListMemberAndNoMatch_ReturnsFalse()
    {
        var expression = new BinaryExpression(
            new PropertyReference("status"),
            BinaryOperator.NotIn,
            new ValueList(
                [new Literal("active", LiteralType.Text), new Literal(null, LiteralType.Null)]));

        InMemoryFilterEvaluator.Evaluate(
            expression,
            CreateProperties("""{"status":"inactive"}""")).Should().BeFalse();
    }

    [UnitTest]
    public void Evaluate_UnknownAndFalse_ReturnsFalse()
    {
        var expression = new BinaryExpression(
            new Literal(null, LiteralType.Null),
            BinaryOperator.And,
            new Literal(false, LiteralType.Boolean));

        InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("{}")).Should().BeFalse();
    }

    [UnitTest]
    public void Evaluate_UnknownOrTrue_ReturnsTrue()
    {
        var expression = new BinaryExpression(
            new Literal(null, LiteralType.Null),
            BinaryOperator.Or,
            new Literal(true, LiteralType.Boolean));

        InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("{}")).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(256, 'a')]
    [InlineData(32, '_')]
    public void Evaluate_Like_AcceptsPatternAtBoundary(int count, char character)
    {
        var expression = new BinaryExpression(new PropertyReference("name"), BinaryOperator.Like,
            new Literal(new string(character, count), LiteralType.Text));
        var properties = CreateProperties($"{{\"name\":\"{new string('a', count)}\"}}");

        InMemoryFilterEvaluator.Evaluate(expression, properties).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(257, 'a')]
    [InlineData(33, '_')]
    public void Evaluate_Like_RefusesPatternBeyondBoundary(int count, char character)
    {
        var expression = new BinaryExpression(new PropertyReference("name"), BinaryOperator.Like,
            new Literal(new string(character, count), LiteralType.Text));
        var properties = CreateProperties($"{{\"name\":\"{new string('a', count)}\"}}");

        Action act = () => InMemoryFilterEvaluator.Evaluate(expression, properties);

        act.Should().Throw<UnevaluableLikePatternException>();
    }

    [UnitTheory]
    [InlineData(-1, "{\"population\":-1}")]
    [InlineData(-1.5, "{\"population\":-1.5}")]
    public void Evaluate_AndValidate_NegatedNumericLiteral_MatchesTargetValue(double expected, string propertiesJson)
    {
        var expression = BuildNegatedEquality(expected);

        InMemoryFilterEvaluator.TryValidateStreamingExpression(expression, out var error).Should().BeTrue(error);
        InMemoryFilterEvaluator.Evaluate(expression, CreateProperties(propertiesJson)).Should().BeTrue();
    }

    [UnitTest]
    public void Evaluate_AndValidate_NegatedNumericLiteral_DoesNotMatchDifferentValue()
    {
        var expression = BuildNegatedEquality(-1);

        InMemoryFilterEvaluator.TryValidateStreamingExpression(expression, out var error).Should().BeTrue(error);
        InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("{\"population\":2}")).Should().BeFalse();
    }

    private static BinaryExpression BuildNegatedEquality(double expected)
    {
        FilterExpression literal = expected % 1 == 0
            ? new Literal((long)-expected, LiteralType.Number)
            : new Literal(-expected, LiteralType.Number);
        return new BinaryExpression(
            new PropertyReference("population"),
            BinaryOperator.Equal,
            new UnaryExpression(UnaryOperator.Negate, literal));
    }

    [UnitTest]
    public void Evaluate_AndValidate_DoubleNegationAndInListWithNegative_MatchCorrectly()
    {
        var negOne = new UnaryExpression(UnaryOperator.Negate, new Literal(1L, LiteralType.Number));
        var doubleNeg = new UnaryExpression(UnaryOperator.Negate, negOne);
        var inExpr = new BinaryExpression(
            new PropertyReference("population"),
            BinaryOperator.In,
            new ValueList([negOne, new Literal(3L, LiteralType.Number)]));
        var eqDoubleNeg = new BinaryExpression(new PropertyReference("population"), BinaryOperator.Equal, doubleNeg);

        InMemoryFilterEvaluator.TryValidateStreamingExpression(inExpr, out var inError).Should().BeTrue(inError);
        InMemoryFilterEvaluator.TryValidateStreamingExpression(eqDoubleNeg, out var dnError).Should().BeTrue(dnError);
        InMemoryFilterEvaluator.Evaluate(inExpr, CreateProperties("""{"population":-1}""")).Should().BeTrue();
        InMemoryFilterEvaluator.Evaluate(inExpr, CreateProperties("""{"population":2}""")).Should().BeFalse();
        InMemoryFilterEvaluator.Evaluate(eqDoubleNeg, CreateProperties("""{"population":1}""")).Should().BeTrue();
        InMemoryFilterEvaluator.Evaluate(eqDoubleNeg, CreateProperties("""{"population":-1}""")).Should().BeFalse();
    }

    [UnitTest]
    public void Evaluate_AndValidate_NegatedLongMinValue_DoesNotOverflow()
    {
        var expression = new BinaryExpression(
            new PropertyReference("population"),
            BinaryOperator.GreaterThan,
            new UnaryExpression(UnaryOperator.Negate, new Literal(long.MinValue, LiteralType.Number)));

        InMemoryFilterEvaluator.TryValidateStreamingExpression(expression, out var error).Should().BeTrue(error);
        InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("""{"population":1}""")).Should().BeFalse();
    }

    [UnitTest]
    public void TryValidateStreamingExpression_NegatedPropertyOrText_IsRejected()
    {
        var negProperty = new BinaryExpression(
            new PropertyReference("population"),
            BinaryOperator.Equal,
            new UnaryExpression(UnaryOperator.Negate, new PropertyReference("other")));
        var negText = new BinaryExpression(
            new PropertyReference("population"),
            BinaryOperator.Equal,
            new UnaryExpression(UnaryOperator.Negate, new Literal("abc", LiteralType.Text)));

        InMemoryFilterEvaluator.TryValidateStreamingExpression(negProperty, out _).Should().BeFalse();
        InMemoryFilterEvaluator.TryValidateStreamingExpression(negText, out _).Should().BeFalse();
    }

    [UnitTest]
    public void Evaluate_DateTimeStringLiteralWithoutOffset_UsesUtcNotHostLocal()
    {
        var expression = new BinaryExpression(
            new PropertyReference("ts"),
            BinaryOperator.Equal,
            new Literal("2025-01-01T12:00:00", LiteralType.DateTime));

        InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("""{"ts":"2025-01-01T12:00:00Z"}"""))
            .Should().BeTrue();
        InMemoryFilterEvaluator.Evaluate(expression, CreateProperties("""{"ts":"2025-01-01T12:00:00"}"""))
            .Should().BeTrue();
    }

    private static Dictionary<string, JsonElement> CreateProperties(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement
            .EnumerateObject()
            .ToDictionary(
                static property => property.Name,
                static property => property.Value.Clone(),
                StringComparer.Ordinal);
    }
}
