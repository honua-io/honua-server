// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.OData;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Queries.Filters.OData;

public class ODataFilterParserTests
{
    private readonly ODataFilterParser _parser = new();

    [UnitTest]
    public void Parse_BareProperty_RejectsFilterThatIsNotABooleanPredicate()
    {
        var act = () => _parser.Parse("result");

        act.Should().Throw<ODataFilterParseException>()
            .WithMessage("*must be a boolean expression*");
    }

    [UnitTest]
    public void ParseOrderExpression_BarePropertyAndArithmetic_AreSortKeys()
    {
        var property = _parser.ParseOrderExpression("result");
        property.Should().BeOfType<PropertyReference>();
        ((PropertyReference)property).PropertyName.Should().Be("result");

        var arithmetic = (BinaryExpression)_parser.ParseOrderExpression("result add 0");
        arithmetic.Operator.Should().Be(BinaryOperator.Add);
        ((PropertyReference)arithmetic.Left).PropertyName.Should().Be("result");
        ((Literal)arithmetic.Right).Value.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("properties/site/name")]
    [InlineData("Datastreams/Observations/FeatureOfInterest/id")]
    [InlineData("unitOfMeasurement/name")]
    public void Parse_PropertyPath_PreservesAllSegments(string path)
    {
        var expression = (UnaryExpression)_parser.Parse(path + " eq null");
        ((PropertyReference)expression.Operand).PropertyName.Should().Be(path);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("properties//name eq 1")]
    [InlineData("properties/ eq 1")]
    [InlineData("properties/1 eq 1")]
    public void Parse_InvalidPropertyPath_RejectsEmptyOrInvalidSegments(string filter)
    {
        Action parse = () => _parser.Parse(filter);
        parse.Should().Throw<ODataFilterParseException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SubstringOf_SearchesFirstArgumentInsideSecond()
    {
        var expression = (BinaryExpression)_parser.Parse("substringof('Sensor Things',description)");
        var position = (FunctionCall)expression.Left;
        position.FunctionName.Should().Be("POSITION");
        ((Literal)position.Arguments[0]).Value.Should().Be("Sensor Things");
        ((PropertyReference)position.Arguments[1]).PropertyName.Should().Be("description");
    }

    #region Not Operator Precedence

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NotPrecedence_BindsTighterThanOr()
    {
        // "not A eq 1 or B eq 2" should parse as "((not A) eq 1) or (B eq 2)"
        var result = _parser.Parse("not A eq 1 or B eq 2");

        result.Should().BeOfType<BinaryExpression>();
        var orExpr = (BinaryExpression)result;
        orExpr.Operator.Should().Be(BinaryOperator.Or);

        orExpr.Left.Should().BeOfType<BinaryExpression>();
        var comparison = (BinaryExpression)orExpr.Left;
        comparison.Operator.Should().Be(BinaryOperator.Equal);

        comparison.Left.Should().BeOfType<UnaryExpression>();
        var notExpr = (UnaryExpression)comparison.Left;
        notExpr.Operator.Should().Be(UnaryOperator.Not);
        notExpr.Operand.Should().BeOfType<PropertyReference>();
        ((PropertyReference)notExpr.Operand).PropertyName.Should().Be("A");

        ((Literal)comparison.Right).Value.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NotPrecedence_BindsTighterThanAnd()
    {
        // "not A eq 1 and B eq 2" should parse as "((not A) eq 1) and (B eq 2)"
        var result = _parser.Parse("not A eq 1 and B eq 2");

        result.Should().BeOfType<BinaryExpression>();
        var andExpr = (BinaryExpression)result;
        andExpr.Operator.Should().Be(BinaryOperator.And);

        andExpr.Left.Should().BeOfType<BinaryExpression>();
        var comparison = (BinaryExpression)andExpr.Left;
        comparison.Operator.Should().Be(BinaryOperator.Equal);

        comparison.Left.Should().BeOfType<UnaryExpression>();
        var notExpr = (UnaryExpression)comparison.Left;
        notExpr.Operator.Should().Be(UnaryOperator.Not);
        notExpr.Operand.Should().BeOfType<PropertyReference>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_DoubleNot_ParsesCorrectly()
    {
        var result = _parser.Parse("not not active eq true");

        result.Should().BeOfType<BinaryExpression>();
        var comparison = (BinaryExpression)result;
        comparison.Operator.Should().Be(BinaryOperator.Equal);

        comparison.Left.Should().BeOfType<UnaryExpression>();
        var outer = (UnaryExpression)comparison.Left;
        outer.Operator.Should().Be(UnaryOperator.Not);

        outer.Operand.Should().BeOfType<UnaryExpression>();
        var inner = (UnaryExpression)outer.Operand;
        inner.Operator.Should().Be(UnaryOperator.Not);
        inner.Operand.Should().BeOfType<PropertyReference>();

        comparison.Right.Should().BeOfType<Literal>();
        ((Literal)comparison.Right).Value.Should().Be(true);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NotWithParentheses_AppliesToComparisonExpression()
    {
        var result = _parser.Parse("not (A eq 1)");

        result.Should().Be(_parser.Parse("A ne 1"));
    }

    #endregion

    #region In Operator

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_InOperator_WithStrings_ProducesBinaryExpressionWithValueList()
    {
        var result = _parser.Parse("status in ('active','pending')");

        result.Should().BeOfType<BinaryExpression>();
        var binary = (BinaryExpression)result;
        binary.Operator.Should().Be(BinaryOperator.In);

        binary.Left.Should().BeOfType<PropertyReference>();
        ((PropertyReference)binary.Left).PropertyName.Should().Be("status");

        binary.Right.Should().BeOfType<ValueList>();
        var values = (ValueList)binary.Right;
        values.Values.Should().HaveCount(2);
        ((Literal)values.Values[0]).Value.Should().Be("active");
        ((Literal)values.Values[1]).Value.Should().Be("pending");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_InOperator_WithIntegers_ProducesValueList()
    {
        var result = _parser.Parse("id in (1,2,3)");

        result.Should().BeOfType<BinaryExpression>();
        var binary = (BinaryExpression)result;
        binary.Operator.Should().Be(BinaryOperator.In);

        var values = (ValueList)binary.Right;
        values.Values.Should().HaveCount(3);
        ((Literal)values.Values[0]).Value.Should().Be(1);
        ((Literal)values.Values[1]).Value.Should().Be(2);
        ((Literal)values.Values[2]).Value.Should().Be(3);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_InOperator_EmptyList_ProducesEmptyValueList()
    {
        var result = _parser.Parse("status in ()");

        result.Should().BeOfType<BinaryExpression>();
        var binary = (BinaryExpression)result;
        binary.Operator.Should().Be(BinaryOperator.In);

        var values = (ValueList)binary.Right;
        values.Values.Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_InOperator_CombinedWithAnd_ParsesCorrectly()
    {
        var result = _parser.Parse("status in ('active','pending') and priority eq 1");

        result.Should().BeOfType<BinaryExpression>();
        var andExpr = (BinaryExpression)result;
        andExpr.Operator.Should().Be(BinaryOperator.And);

        andExpr.Left.Should().BeOfType<BinaryExpression>();
        var inExpr = (BinaryExpression)andExpr.Left;
        inExpr.Operator.Should().Be(BinaryOperator.In);
    }

    #endregion

    #region Unary Negation

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_UnaryNegation_Property_ProducesNegateExpression()
    {
        var result = _parser.Parse("-population gt 0");

        result.Should().BeOfType<BinaryExpression>();
        var comparison = (BinaryExpression)result;
        comparison.Operator.Should().Be(BinaryOperator.GreaterThan);

        comparison.Left.Should().BeOfType<UnaryExpression>();
        var negate = (UnaryExpression)comparison.Left;
        negate.Operator.Should().Be(UnaryOperator.Negate);
        negate.Operand.Should().BeOfType<PropertyReference>();
        ((PropertyReference)negate.Operand).PropertyName.Should().Be("population");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_UnaryNegation_InArithmetic_ParsesCorrectly()
    {
        // "price add -discount gt 0" means "price + (-discount) > 0"
        var result = _parser.Parse("price add -discount gt 0");

        result.Should().BeOfType<BinaryExpression>();
        var comparison = (BinaryExpression)result;
        comparison.Operator.Should().Be(BinaryOperator.GreaterThan);

        var addExpr = (BinaryExpression)comparison.Left;
        addExpr.Operator.Should().Be(BinaryOperator.Add);

        addExpr.Right.Should().BeOfType<UnaryExpression>();
        var negate = (UnaryExpression)addExpr.Right;
        negate.Operator.Should().Be(UnaryOperator.Negate);
        ((PropertyReference)negate.Operand).PropertyName.Should().Be("discount");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_GeometryLiteral_WithTooManyVertices_ThrowsODataFilterParseException()
    {
        var points = string.Join(",", Enumerable.Range(0, 50_001).Select(i => $"{i} 0"));
        var filter = $"geo.intersects(geom, geography'LINESTRING({points})')";

        var act = () => _parser.Parse(filter);

        act.Should().Throw<ODataFilterParseException>()
            .WithMessage("*maximum geometry complexity*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_GeographyLiteralLongerThanStringLiteralLimit_Parses()
    {
        // Typed geometry literals share the quoted token but keep the geometry text limit.
        var points = string.Join(",", Enumerable.Range(0, 10_000).Select(i => $"{i}.123456 0.123456"));
        points.Length.Should().BeGreaterThan(FilterParserGuard.MaxStringLiteralLength);

        var result = _parser.Parse($"geo.intersects(geom, geography'LINESTRING({points})')");

        result.Should().BeOfType<SpatialPredicate>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_TextLiteralBeyondStringLiteralLimit_ThrowsODataFilterParseException()
    {
        var filter = $"Name eq '{new string('a', FilterParserGuard.MaxStringLiteralLength + 1)}'";

        var act = () => _parser.Parse(filter);

        act.Should().Throw<ODataFilterParseException>()
            .WithMessage($"*maximum string literal length of {FilterParserGuard.MaxStringLiteralLength}*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_QuotedLiteralBeyondGeometryTextLimit_ThrowsWhileLexing()
    {
        var filter = $"Name eq '{new string('a', FilterParserGuard.MaxGeometryTextBytes + 1)}'";

        var act = () => _parser.Parse(filter);

        act.Should().Throw<ODataFilterParseException>()
            .WithMessage($"*Quoted literal exceeds the maximum length of {FilterParserGuard.MaxGeometryTextBytes} characters*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_WithNestedParenthesesBeyondLimit_ThrowsODataFilterParseException()
    {
        var filter = string.Concat(Enumerable.Repeat("(", FilterParserGuard.MaxExpressionDepth + 1)) +
            "Name eq 'deep'" +
            string.Concat(Enumerable.Repeat(")", FilterParserGuard.MaxExpressionDepth + 1));

        var act = () => _parser.Parse(filter);

        act.Should().Throw<ODataFilterParseException>()
            .WithMessage($"*maximum nesting depth of {FilterParserGuard.MaxExpressionDepth}*");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("and")]
    [InlineData("or")]
    public void Parse_FlatLogicalSequenceBeyondOperandLimit_ThrowsODataFilterParseException(string keyword)
    {
        var filter = string.Join($" {keyword} ", Enumerable.Repeat("Name eq 'a'", FilterParserGuard.MaxExpressionDepth + 1));

        var act = () => _parser.Parse(filter);

        act.Should().Throw<ODataFilterParseException>()
            .WithMessage($"*maximum nesting depth of {FilterParserGuard.MaxExpressionDepth}*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_InListBeyondLimit_ThrowsODataFilterParseExceptionReportingMaximum()
    {
        var values = string.Join(",", Enumerable.Range(1, FilterParserGuard.MaxInListSize + 1));
        var act = () => _parser.Parse($"ObjectId in ({values})");

        act.Should().Throw<ODataFilterParseException>()
            .WithMessage($"*maximum of {FilterParserGuard.MaxInListSize} values*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_InListAtLimit_Succeeds()
    {
        var values = string.Join(",", Enumerable.Range(1, FilterParserGuard.MaxInListSize));

        var result = _parser.Parse($"ObjectId in ({values})");

        result.Should().BeOfType<BinaryExpression>()
            .Which.Operator.Should().Be(BinaryOperator.In);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_FlatLogicalSequenceWithinDepthLimit_ReturnsLeftDeepChain()
    {
        // N comparison operands fold into a tree of depth N + 1.
        var filter = string.Join(" and ", Enumerable.Repeat("Name eq 'a'", FilterParserGuard.MaxExpressionDepth - 1));

        var result = _parser.Parse(filter);

        result.Should().BeOfType<BinaryExpression>().Which.Operator.Should().Be(BinaryOperator.And);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_FlatArithmeticSequenceBeyondDepthLimit_ThrowsODataFilterParseException()
    {
        var filter = "Size" + string.Concat(Enumerable.Repeat(" add 1", FilterParserGuard.MaxExpressionDepth + 1)) + " gt 0";

        var act = () => _parser.Parse(filter);

        act.Should().Throw<ODataFilterParseException>()
            .WithMessage($"*maximum nesting depth of {FilterParserGuard.MaxExpressionDepth}*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NestedNullSafeComparisonsBeyondNodeLimit_ThrowsODataFilterParseException()
    {
        // Each null-safe 'ne' between two nullable operands references its left operand
        // four times, so eight nested comparisons exceed the visited-node limit while
        // their depth of 41 remains inside the nesting-depth limit.
        var filter = "A";
        for (var i = 0; i < 8; i++)
        {
            filter = $"({filter} ne B)";
        }

        var act = () => _parser.Parse(filter);

        act.Should().Throw<ODataFilterParseException>()
            .WithMessage($"*maximum size of {FilterParserGuard.MaxExpressionNodes} nodes*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NestedNullSafeComparisonsWithinNodeLimit_Parses()
    {
        var result = _parser.Parse("((A ne B) ne C) ne D");

        result.Should().BeOfType<BinaryExpression>().Which.Operator.Should().Be(BinaryOperator.Or);
    }

    #endregion

    #region Integer vs Double Literals

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_IntegerLiteral_StoredAsInt()
    {
        var result = _parser.Parse("age eq 42");

        var binary = (BinaryExpression)result;
        var literal = (Literal)binary.Right;
        literal.Value.Should().BeOfType<int>();
        literal.Value.Should().Be(42);
        literal.Type.Should().Be(LiteralType.Number);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_DecimalLiteral_StoredAsDecimal()
    {
        // OData v4 ABNF: a dot-only numeric literal (no exponent) is Edm.Decimal;
        // only scientific-notation forms carry Edm.Double semantics.
        var result = _parser.Parse("rating eq 42.0");

        var binary = (BinaryExpression)result;
        var literal = (Literal)binary.Right;
        literal.Value.Should().BeOfType<decimal>();
        literal.Value.Should().Be(42.0m);
        literal.Type.Should().Be(LiteralType.Number);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_ScientificNotation_StoredAsDouble()
    {
        var result = _parser.Parse("value eq 1e5");

        var binary = (BinaryExpression)result;
        var literal = (Literal)binary.Right;
        literal.Value.Should().BeOfType<double>();
        literal.Value.Should().Be(100000.0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_LargeInteger_StoredAsLong()
    {
        var result = _parser.Parse("id eq 3000000000");

        var binary = (BinaryExpression)result;
        var literal = (Literal)binary.Right;
        literal.Value.Should().BeOfType<long>();
        literal.Value.Should().Be(3000000000L);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_ZeroInteger_StoredAsInt()
    {
        var result = _parser.Parse("count eq 0");

        var binary = (BinaryExpression)result;
        var literal = (Literal)binary.Right;
        literal.Value.Should().BeOfType<int>();
        literal.Value.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NegativeNumberLiteral_StoredAsInt()
    {
        // "-5" as a standalone negative literal (at start of expression before digit)
        var result = _parser.Parse("value eq -5");

        var binary = (BinaryExpression)result;
        var literal = (Literal)binary.Right;
        literal.Value.Should().BeOfType<int>();
        literal.Value.Should().Be(-5);
    }

    #endregion

    #region Null Comparisons

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NullOnRight_ProducesIsNullExpression()
    {
        var result = _parser.Parse("name eq null");

        result.Should().BeOfType<UnaryExpression>();
        var unary = (UnaryExpression)result;
        unary.Operator.Should().Be(UnaryOperator.IsNull);
        unary.Operand.Should().BeOfType<PropertyReference>();
        ((PropertyReference)unary.Operand).PropertyName.Should().Be("name");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NullOnLeft_ProducesIsNullOnProperty()
    {
        // "null eq name" should produce IsNull(name), not IsNull(null)
        var result = _parser.Parse("null eq name");

        result.Should().BeOfType<UnaryExpression>();
        var unary = (UnaryExpression)result;
        unary.Operator.Should().Be(UnaryOperator.IsNull);
        unary.Operand.Should().BeOfType<PropertyReference>();
        ((PropertyReference)unary.Operand).PropertyName.Should().Be("name");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_LiteralEqNull_ProducesIsNullOnLiteral()
    {
        // "'hello' eq null" — the non-null operand ('hello') should be the subject of IsNull
        var result = _parser.Parse("'hello' eq null");

        result.Should().BeOfType<UnaryExpression>();
        var unary = (UnaryExpression)result;
        unary.Operator.Should().Be(UnaryOperator.IsNull);
        unary.Operand.Should().BeOfType<Literal>();
        var literal = (Literal)unary.Operand;
        literal.Value.Should().Be("hello");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NullNeProperty_ProducesIsNotNull()
    {
        var result = _parser.Parse("name ne null");

        result.Should().BeOfType<UnaryExpression>();
        var unary = (UnaryExpression)result;
        unary.Operator.Should().Be(UnaryOperator.IsNotNull);
        unary.Operand.Should().BeOfType<PropertyReference>();
    }

    #endregion

    #region OData 2VL eq/ne Rewrites

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NotEqualStringLiteral_RewritesToNullSafeComparison()
    {
        // OData v4.01: null "is not equal to any value but itself", so
        // `state ne 'California'` must match rows whose state is null. SQL '<>'
        // is 3VL and would silently drop them — the parser rewrites at the
        // protocol boundary so the shared SQL translators stay 3VL for CQL2/FES.
        var result = _parser.Parse("state ne 'California'");

        result.Should().BeOfType<BinaryExpression>();
        var or = (BinaryExpression)result;
        or.Operator.Should().Be(BinaryOperator.Or);

        or.Left.Should().BeOfType<BinaryExpression>();
        var notEqual = (BinaryExpression)or.Left;
        notEqual.Operator.Should().Be(BinaryOperator.NotEqual);
        ((PropertyReference)notEqual.Left).PropertyName.Should().Be("state");
        ((Literal)notEqual.Right).Value.Should().Be("California");

        or.Right.Should().BeOfType<UnaryExpression>();
        var isNull = (UnaryExpression)or.Right;
        isNull.Operator.Should().Be(UnaryOperator.IsNull);
        ((PropertyReference)isNull.Operand).PropertyName.Should().Be("state");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NotEqualLiteralOnLeft_RewritesIsNullOnProperty()
    {
        var result = _parser.Parse("'California' ne state");

        result.Should().BeOfType<BinaryExpression>();
        var or = (BinaryExpression)result;
        or.Operator.Should().Be(BinaryOperator.Or);
        ((BinaryExpression)or.Left).Operator.Should().Be(BinaryOperator.NotEqual);

        or.Right.Should().BeOfType<UnaryExpression>();
        var isNull = (UnaryExpression)or.Right;
        isNull.Operator.Should().Be(UnaryOperator.IsNull);
        ((PropertyReference)isNull.Operand).PropertyName.Should().Be("state");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NotEqualTwoProperties_RewritesToIsDistinctFromExpansion()
    {
        // ((state <> country AND state IS NOT NULL AND country IS NOT NULL)
        //   OR (state IS NULL AND country IS NOT NULL))
        //   OR (state IS NOT NULL AND country IS NULL)
        var result = _parser.Parse("state ne country");

        result.Should().BeOfType<BinaryExpression>();
        var outerOr = (BinaryExpression)result;
        outerOr.Operator.Should().Be(BinaryOperator.Or);

        var innerOr = (BinaryExpression)outerOr.Left;
        innerOr.Operator.Should().Be(BinaryOperator.Or);
        var nonNullArm = (BinaryExpression)innerOr.Left;
        nonNullArm.Operator.Should().Be(BinaryOperator.And);
        ((BinaryExpression)nonNullArm.Left).Operator.Should().Be(BinaryOperator.NotEqual);
        var bothNonNull = (BinaryExpression)nonNullArm.Right;
        bothNonNull.Operator.Should().Be(BinaryOperator.And);
        ((UnaryExpression)bothNonNull.Left).Operator.Should().Be(UnaryOperator.IsNotNull);
        ((UnaryExpression)bothNonNull.Right).Operator.Should().Be(UnaryOperator.IsNotNull);

        var leftNullArm = (BinaryExpression)innerOr.Right;
        leftNullArm.Operator.Should().Be(BinaryOperator.And);
        ((UnaryExpression)leftNullArm.Left).Operator.Should().Be(UnaryOperator.IsNull);
        ((UnaryExpression)leftNullArm.Right).Operator.Should().Be(UnaryOperator.IsNotNull);

        var rightNullArm = (BinaryExpression)outerOr.Right;
        rightNullArm.Operator.Should().Be(BinaryOperator.And);
        ((UnaryExpression)rightNullArm.Left).Operator.Should().Be(UnaryOperator.IsNotNull);
        ((UnaryExpression)rightNullArm.Right).Operator.Should().Be(UnaryOperator.IsNull);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_EqualNonNullLiteral_KeepsPlainEquality()
    {
        // The common property-vs-literal equality stays a plain '=' — the literal can
        // never be null, so no null-safe arm is needed.
        var result = _parser.Parse("state eq 'California'");

        result.Should().BeOfType<BinaryExpression>();
        var binary = (BinaryExpression)result;
        binary.Operator.Should().Be(BinaryOperator.Equal);
        binary.Left.Should().BeOfType<PropertyReference>();
        binary.Right.Should().BeOfType<Literal>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_EqualTwoProperties_RewritesToNullSafeEquality()
    {
        // OData requires `null eq null` to be true; SQL '=' yields UNKNOWN. Two
        // nullable operands therefore gain a both-null disjunct.
        var result = _parser.Parse("state eq country");

        result.Should().BeOfType<BinaryExpression>();
        var or = (BinaryExpression)result;
        or.Operator.Should().Be(BinaryOperator.Or);
        ((BinaryExpression)or.Left).Operator.Should().Be(BinaryOperator.Equal);

        var bothNull = (BinaryExpression)or.Right;
        bothNull.Operator.Should().Be(BinaryOperator.And);
        ((UnaryExpression)bothNull.Left).Operator.Should().Be(UnaryOperator.IsNull);
        ((UnaryExpression)bothNull.Right).Operator.Should().Be(UnaryOperator.IsNull);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NotEq_MatchesBareNeIncludingNullAttribute()
    {
        _parser.Parse("not (state eq 'California')")
            .Should().Be(_parser.Parse("state ne 'California'"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NotEqTwoProperties_MatchesBareNeIncludingNulls()
    {
        _parser.Parse("not (state eq country)")
            .Should().Be(_parser.Parse("state ne country"));
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("eq")]
    [InlineData("gt")]
    [InlineData("ge")]
    [InlineData("lt")]
    [InlineData("le")]
    public void Parse_NotComparison_KeepsNullAttribute(string op)
    {
        var result = _parser.Parse($"not (state {op} 'California')");

        ContainsIsNull(result, "state").Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NotIn_KeepsNullAttribute()
    {
        var result = _parser.Parse("not (state in ('California', 'Nevada'))");

        ContainsIsNull(result, "state").Should().BeTrue();
        InMemoryFilterEvaluator.Evaluate(result, StateProps("California")).Should().BeFalse();
        InMemoryFilterEvaluator.Evaluate(result, StateProps("Nevada")).Should().BeFalse();
        InMemoryFilterEvaluator.Evaluate(result, StateProps("Oregon")).Should().BeTrue();
        InMemoryFilterEvaluator.Evaluate(result, StateProps(null)).Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NotInWithManyValues_UsesFlatNotInAndEvaluatesAccurately()
    {
        var values = string.Join(", ", Enumerable.Range(1, 100).Select(static i => $"'s{i}'"));
        var result = _parser.Parse($"not (state in ({values}))");

        InMemoryFilterEvaluator.Evaluate(result, StateProps("s1")).Should().BeFalse();
        InMemoryFilterEvaluator.Evaluate(result, StateProps("s100")).Should().BeFalse();
        InMemoryFilterEvaluator.Evaluate(result, StateProps("other")).Should().BeTrue();
        InMemoryFilterEvaluator.Evaluate(result, StateProps(null)).Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NotInWithNullAndManyValues_ExcludesNullAndMatches()
    {
        var values = string.Join(", ", Enumerable.Range(1, 60).Select(static i => $"'s{i}'"));
        var result = _parser.Parse($"not (state in (null, {values}))");

        InMemoryFilterEvaluator.Evaluate(result, StateProps("s1")).Should().BeFalse();
        InMemoryFilterEvaluator.Evaluate(result, StateProps("s60")).Should().BeFalse();
        InMemoryFilterEvaluator.Evaluate(result, StateProps("other")).Should().BeTrue();
        InMemoryFilterEvaluator.Evaluate(result, StateProps(null)).Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("not contains(name, 'foo')")]
    [InlineData("not startswith(name, 'foo')")]
    [InlineData("not endswith(name, 'foo')")]
    public void Parse_NotStringPredicate_DoesNotWrapWithIsNull(string filter)
    {
        var result = _parser.Parse(filter);

        var unary = result.Should().BeOfType<UnaryExpression>().Subject;
        unary.Operator.Should().Be(UnaryOperator.Not);
        unary.Operand.Should().BeOfType<BinaryExpression>();
        ContainsIsNull(result, "name").Should().BeFalse();
    }

    private static Dictionary<string, JsonElement> StateProps(string? state)
        => new() { ["state"] = JsonSerializer.SerializeToElement(state) };

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NotEmptyIn_StaysBooleanNegation()
    {
        var result = _parser.Parse("not (status in ())");

        result.Should().BeOfType<UnaryExpression>();
        ((UnaryExpression)result).Operator.Should().Be(UnaryOperator.Not);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("ge", null, null, false)]
    [InlineData("le", null, null, false)]
    [InlineData("ge", null, 1, true)]
    [InlineData("le", null, 1, true)]
    [InlineData("ge", 1, null, true)]
    [InlineData("le", 1, null, true)]
    [InlineData("ge", 1, 1, false)]
    [InlineData("le", 1, 1, false)]
    [InlineData("ge", 1, 2, true)]
    [InlineData("le", 1, 2, false)]
    [InlineData("ge", 2, 1, false)]
    [InlineData("le", 2, 1, true)]
    [InlineData("gt", null, null, true)]
    [InlineData("lt", null, null, true)]
    public void Parse_NegatedRelationalComparison_EvaluatesODataNullTruthTable(
        string op, int? left, int? right, bool expected)
    {
        var properties = new Dictionary<string, JsonElement>
        {
            ["A"] = JsonSerializer.SerializeToElement(left),
            ["B"] = JsonSerializer.SerializeToElement(right)
        };

        InMemoryFilterEvaluator.Evaluate(_parser.Parse($"not (A {op} B)"), properties)
            .Should().Be(expected);
        InMemoryFilterEvaluator.Evaluate(_parser.Parse($"not (not (A {op} B))"), properties)
            .Should().Be(!expected);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("ge", true)]
    [InlineData("le", true)]
    [InlineData("gt", false)]
    [InlineData("lt", false)]
    public void Parse_RelationalComparisonWithLiteralNull_EvaluatesODataTruthTable(
        string op, bool bothNullMatches)
    {
        foreach (int? value in new int?[] { null, 1 })
        {
            var properties = new Dictionary<string, JsonElement>
            {
                ["A"] = JsonSerializer.SerializeToElement(value)
            };
            var expected = value is null && bothNullMatches;
            foreach (var filter in new[] { $"A {op} null", $"null {op} A" })
            {
                InMemoryFilterEvaluator.Evaluate(_parser.Parse(filter), properties)
                    .Should().Be(expected, filter);
                InMemoryFilterEvaluator.Evaluate(_parser.Parse($"not ({filter})"), properties)
                    .Should().Be(!expected, filter);
            }
        }

        var empty = new Dictionary<string, JsonElement>();
        InMemoryFilterEvaluator.Evaluate(_parser.Parse($"null {op} null"), empty)
            .Should().Be(bothNullMatches);
        InMemoryFilterEvaluator.Evaluate(_parser.Parse($"not (null {op} null)"), empty)
            .Should().Be(!bothNullMatches);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("eq", null, null, true)]
    [InlineData("ne", null, null, false)]
    [InlineData("eq", null, 1, false)]
    [InlineData("ne", null, 1, true)]
    [InlineData("eq", 1, null, false)]
    [InlineData("ne", 1, null, true)]
    [InlineData("eq", 1, 1, true)]
    [InlineData("ne", 1, 1, false)]
    [InlineData("eq", 1, 2, false)]
    [InlineData("ne", 1, 2, true)]
    public void Parse_NestedEqualityNegation_EvaluatesODataNullTruthTable(
        string op, int? left, int? right, bool expected)
    {
        var properties = new Dictionary<string, JsonElement>
        {
            ["A"] = JsonSerializer.SerializeToElement(left),
            ["B"] = JsonSerializer.SerializeToElement(right)
        };

        InMemoryFilterEvaluator.Evaluate(_parser.Parse($"A {op} B"), properties)
            .Should().Be(expected);
        InMemoryFilterEvaluator.Evaluate(_parser.Parse($"not (A {op} B)"), properties)
            .Should().Be(!expected);
        InMemoryFilterEvaluator.Evaluate(_parser.Parse($"not (not (A {op} B))"), properties)
            .Should().Be(expected);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(null, null, true)]
    [InlineData(null, 1, false)]
    [InlineData(1, null, false)]
    [InlineData(1, 1, true)]
    [InlineData(1, 2, false)]
    public void Parse_NestedMembershipNegation_UsesNullSafeEquality(
        int? left, int? right, bool expected)
    {
        var properties = new Dictionary<string, JsonElement>
        {
            ["A"] = JsonSerializer.SerializeToElement(left),
            ["B"] = JsonSerializer.SerializeToElement(right)
        };

        InMemoryFilterEvaluator.Evaluate(_parser.Parse("not (A in (B))"), properties)
            .Should().Be(!expected);
        InMemoryFilterEvaluator.Evaluate(_parser.Parse("not (not (A in (B)))"), properties)
            .Should().Be(expected);
    }

    private static bool ContainsIsNull(FilterExpression expression, string property)
        => expression switch
        {
            UnaryExpression { Operator: UnaryOperator.IsNull, Operand: PropertyReference { PropertyName: var name } }
                => name == property,
            UnaryExpression unary => ContainsIsNull(unary.Operand, property),
            BinaryExpression binary => ContainsIsNull(binary.Left, property) || ContainsIsNull(binary.Right, property),
            _ => false
        };

    #endregion

    #region Geo Functions

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_GeoLength_MapsToGeoLengthFunction()
    {
        var result = _parser.Parse("geo.length(Geometry) gt 100");

        result.Should().BeOfType<BinaryExpression>();
        var binary = (BinaryExpression)result;
        binary.Operator.Should().Be(BinaryOperator.GreaterThan);

        binary.Left.Should().BeOfType<FunctionCall>();
        var function = (FunctionCall)binary.Left;
        function.FunctionName.Should().Be("GEOLENGTH");
        function.Arguments.Should().HaveCount(1);
        function.Arguments[0].Should().BeOfType<PropertyReference>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_GeoLength_WrongArgumentCount_Throws()
    {
        var act = () => _parser.Parse("geo.length(Geometry, Geometry) gt 100");

        act.Should().Throw<ArgumentException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_GeoIntersects_MarksPredicateGeodesic()
    {
        // OData geo.intersects carries Edm.Geography geodesic semantics. The flag is
        // the protocol marker SQL translators key on; CQL2/FES parsers never set it,
        // keeping the divergence protocol-scoped.
        var result = _parser.Parse("geo.intersects(Geometry, geography'POINT(1 2)')");

        result.Should().BeOfType<SpatialPredicate>();
        var spatial = (SpatialPredicate)result;
        spatial.Operator.Should().Be(SpatialOperator.Intersects);
        spatial.Geodesic.Should().BeTrue();
        spatial.Right.Should().BeOfType<GeometryLiteral>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_GeoIntersectsWholeWorldEnvelope_FallsBackToPlanar()
    {
        // PostGIS geography collapses the whole-world rectangle (pole vertices and
        // 360°-longitude edges) into a zero-area ring that matches nothing, so this
        // ubiquitous "no spatial constraint" envelope must stay on the planar path.
        var result = _parser.Parse(
            "geo.intersects(Geometry, geography'POLYGON((-180 -90, 180 -90, 180 90, -180 90, -180 -90))')");

        result.Should().BeOfType<SpatialPredicate>();
        ((SpatialPredicate)result).Geodesic.Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_GeoIntersectsAntimeridianPolygon_StaysGeodesic()
    {
        // Dateline-crossing polygons are exactly the case geography evaluates
        // correctly via shortest-path edges; they remain geodesic-eligible.
        var result = _parser.Parse(
            "geo.intersects(Geometry, geography'POLYGON((170 -10, -170 -10, -170 10, 170 10, 170 -10))')");

        result.Should().BeOfType<SpatialPredicate>();
        ((SpatialPredicate)result).Geodesic.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("st_relate(Geometry, geography'POINT(1 2)', 'T********')")]
    [InlineData("geo.relate(Geometry, geography'POINT(1 2)', '0F12tf***')")]
    public void Parse_StRelateAndGeoRelate_WithValidDe9ImPattern_ReturnsFunctionCall(string filter)
    {
        var result = _parser.Parse(filter);

        var function = result.Should().BeOfType<FunctionCall>().Subject;
        function.FunctionName.Should().Be("ST_RELATE");
        function.Arguments.Should().HaveCount(3);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("st_relate(Geometry, geography'POINT(1 2)', 'TOO_SHORT')")]
    [InlineData("st_relate(Geometry, geography'POINT(1 2)', 'T*******')")]
    [InlineData("geo.relate(Geometry, geography'POINT(1 2)', 'T*******X')")]
    [InlineData("st_relate(Geometry, geography'POINT(1 2)', 123456789)")]
    public void Parse_StRelateAndGeoRelate_WithInvalidDe9ImPattern_ThrowsODataFilterParseException(string filter)
    {
        var act = () => _parser.Parse(filter);

        act.Should().Throw<ODataFilterParseException>()
            .WithMessage("*DE-9IM*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_AntimeridianCrossingGeographyPolygonWithPlanarSelfIntersection_SucceedsForGeographyAndRejectsForGeometry()
    {
        const string wkt = "POLYGON((170 0, -175 -10, -170 0, -175 10, 175 -1, 170 0))";

        var geographyResult = _parser.Parse($"geo.intersects(Geometry, geography'{wkt}')");
        geographyResult.Should().BeOfType<SpatialPredicate>();

        var geometryAct = () => _parser.Parse($"st_intersects(Geometry, geometry'SRID=4326;{wkt}')");
        geometryAct.Should().Throw<ODataFilterParseException>();
    }

    #endregion

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("\u0928\u093e\u092e")]
    [InlineData("e\u0301")]
    [InlineData("\U00010400")]
    [InlineData("\U00020000/\U00010400")]
    public void Parse_UnicodeIdentifiersWithCombiningMarksAndSupplementaryRunes_Succeeds(string identifier)
    {
        var binary = _parser.Parse($"{identifier} eq 'x'").Should().BeOfType<BinaryExpression>().Subject;
        binary.Operator.Should().Be(BinaryOperator.Equal);
        binary.Left.Should().BeOfType<PropertyReference>().Which.PropertyName.Should().Be(identifier);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("A in (1, null)", 1, true)]
    [InlineData("A in (1, null)", 2, false)]
    [InlineData("A in (1, null)", null, true)]
    [InlineData("A in (null)", 1, false)]
    [InlineData("A in (null)", null, true)]
    public void Parse_InOperatorWithNullLiteral_MatchesNullRows(string filter, int? value, bool expected)
        => AssertMatchAndComplement(filter, RowOf(("A", value)), expected);

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("A in (B)", null, null, true)]
    [InlineData("A in (B)", null, 1, false)]
    [InlineData("A in (B)", 1, null, false)]
    [InlineData("A in (B)", 1, 1, true)]
    [InlineData("A in (B)", 1, 2, false)]
    [InlineData("A in (1, B)", null, null, true)]
    [InlineData("A in (1, B)", null, 1, false)]
    [InlineData("A in (1, B)", 1, null, true)]
    [InlineData("A in (1, B)", 3, 2, false)]
    [InlineData("A in (null, B)", null, 2, true)]
    [InlineData("A in (null, B)", 3, 2, false)]
    public void Parse_InOperatorWithPropertyOperand_UsesNullSafeEquality(string filter, int? left, int? right, bool expected)
        => AssertMatchAndComplement(filter, RowOf(("A", left), ("B", right)), expected);

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void Parse_InOperatorWithManyPropertyOperands_StaysWithinTheDepthLimit(int value, bool expected)
    {
        var members = string.Join(", ", Enumerable.Range(0, 200).Select(static index => $"P{index}"));

        var filter = _parser.Parse($"A in ({members})");

        InMemoryFilterEvaluator.Evaluate(filter, RowOf(("A", value), ("P199", 3))).Should().Be(expected);
    }

    private void AssertMatchAndComplement(string filter, Dictionary<string, JsonElement> row, bool expected)
    {
        InMemoryFilterEvaluator.Evaluate(_parser.Parse(filter), row).Should().Be(expected, "the filter is {0}", filter);
        InMemoryFilterEvaluator.Evaluate(_parser.Parse($"not ({filter})"), row)
            .Should().Be(!expected, "the filter is not ({0})", filter);
    }

    private static Dictionary<string, JsonElement> RowOf(params (string Name, int? Value)[] fields)
        => fields.ToDictionary(static field => field.Name, static field => JsonSerializer.SerializeToElement(field.Value));
}
