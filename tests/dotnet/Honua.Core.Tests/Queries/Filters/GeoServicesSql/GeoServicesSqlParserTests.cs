// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Linq;
using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.GeoServicesSql;

namespace Honua.Core.Tests.Queries.Filters.GeoServicesSql;

public class GeoServicesSqlParserTests
{
    private readonly GeoServicesSqlParser _parser = new();

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("\"category\" = 'A' AND \"value\" >= 60")]
    [InlineData("[category] = 'A' AND [value] >= 60")]
    [InlineData("category = 'A' AND value >= 60")]
    public void Parse_DelimitedCompoundFilter_UsesSchemaFieldNames(string filter)
    {
        var expression = (BinaryExpression)_parser.Parse(filter);
        expression.Operator.Should().Be(BinaryOperator.And);
        var category = (BinaryExpression)expression.Left;
        var value = (BinaryExpression)expression.Right;
        ((PropertyReference)category.Left).PropertyName.Should().Be("category");
        ((Literal)category.Right).Value.Should().Be("A");
        ((PropertyReference)value.Left).PropertyName.Should().Be("value");
        ((Literal)value.Right).Value.Should().Be(60L);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("名前 = '名-B2'", "名前")]
    [InlineData("länge_straße = '名-B2'", "länge_straße")]
    [InlineData("ʻāina_inoa = '名-B2'", "ʻāina_inoa")]
    [InlineData("x\u0301y2 = '名-B2'", "x\u0301y2")]
    [InlineData("\U00020BB7_name = '名-B2'", "\U00020BB7_name")]
    public void Parse_BareNonAsciiIdentifier_ReturnsPropertyReference(string filter, string field)
    {
        var expression = (BinaryExpression)_parser.Parse(filter);
        ((PropertyReference)expression.Left).PropertyName.Should().Be(field);
        ((Literal)expression.Right).Value.Should().Be("名-B2");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_LoneSurrogateInIdentifier_IsRejected()
    {
        var parse = () => _parser.Parse("a\uD842 = 'x'");
        parse.Should().Throw<ArgumentException>();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("\"layer\".\"name\" = 'Test Feature'")]
    [InlineData("[layer].[name] = 'Test Feature'")]
    public void Parse_DelimitedQualifiedIdentifier_RemovesEachDelimiter(string filter)
    {
        var expression = (BinaryExpression)_parser.Parse(filter);
        ((PropertyReference)expression.Left).PropertyName.Should().Be("layer.name");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SimpleEquality_ReturnsBinaryExpression()
    {
        var expression = _parser.Parse("name = 'Test Feature'");

        expression.Should().BeOfType<BinaryExpression>();
        var binary = (BinaryExpression)expression;
        binary.Operator.Should().Be(BinaryOperator.Equal);

        var left = (PropertyReference)binary.Left;
        var right = (Literal)binary.Right;

        left.PropertyName.Should().Be("name");
        right.Type.Should().Be(LiteralType.Text);
        right.Value.Should().Be("Test Feature");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_InList_ReturnsValueList()
    {
        var expression = _parser.Parse("category IN ('test', 'sample')");

        expression.Should().BeOfType<BinaryExpression>();
        var binary = (BinaryExpression)expression;
        binary.Operator.Should().Be(BinaryOperator.In);

        binary.Right.Should().BeOfType<ValueList>();
        var values = ((ValueList)binary.Right).Values;
        values.Should().HaveCount(2);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_Between_ReturnsRangeExpression()
    {
        var expression = _parser.Parse("value BETWEEN 1 AND 5");

        expression.Should().BeOfType<BinaryExpression>();
        var binary = (BinaryExpression)expression;
        binary.Operator.Should().Be(BinaryOperator.And);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_WithNestedParenthesesBeyondLimit_ThrowsArgumentException()
    {
        var filter = string.Concat(Enumerable.Repeat("(", FilterParserGuard.MaxExpressionDepth + 1)) +
            "name = 'deep'" +
            string.Concat(Enumerable.Repeat(")", FilterParserGuard.MaxExpressionDepth + 1));

        var act = () => _parser.Parse(filter);

        act.Should().Throw<ArgumentException>()
            .WithMessage($"*maximum nesting depth of {FilterParserGuard.MaxExpressionDepth}*");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("AND")]
    [InlineData("OR")]
    public void Parse_FlatLogicalSequenceBeyondOperandLimit_ThrowsArgumentException(string keyword)
    {
        var filter = string.Join($" {keyword} ", Enumerable.Repeat("name = 'a'", FilterParserGuard.MaxExpressionDepth + 1));

        var act = () => _parser.Parse(filter);

        act.Should().Throw<ArgumentException>()
            .WithMessage($"*maximum nesting depth of {FilterParserGuard.MaxExpressionDepth}*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_FlatLogicalSequenceWithinDepthLimit_ReturnsLeftDeepChain()
    {
        // N comparison operands fold into a tree of depth N + 1.
        var filter = string.Join(" OR ", Enumerable.Repeat("name = 'a'", FilterParserGuard.MaxExpressionDepth - 1));

        var expression = _parser.Parse(filter);

        expression.Should().BeOfType<BinaryExpression>().Which.Operator.Should().Be(BinaryOperator.Or);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_FlatArithmeticSequenceBeyondDepthLimit_ThrowsArgumentException()
    {
        var filter = "size" + string.Concat(Enumerable.Repeat(" + 1", FilterParserGuard.MaxExpressionDepth + 1)) + " > 0";

        var act = () => _parser.Parse(filter);

        act.Should().Throw<ArgumentException>()
            .WithMessage($"*maximum nesting depth of {FilterParserGuard.MaxExpressionDepth}*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_DateLiteral_ProducesDateOnly()
    {
        var expression = _parser.Parse("timestamp >= #2024-01-01#");

        var binary = (BinaryExpression)expression;
        var literal = (Literal)binary.Right;
        literal.Type.Should().Be(LiteralType.Date);
        literal.Value.Should().Be(DateOnly.Parse("2024-01-01", CultureInfo.InvariantCulture));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_TimestampLiteralWithoutOffset_AcceptedAsUtc()
    {
        // The canonical SQL-92 TIMESTAMP literal the GSR SDK emits carries no
        // timezone offset; real GSR accepts it. The parser
        // must treat it as naive/UTC instead of rejecting it as ambiguous.
        var expression = _parser.Parse("event_date > TIMESTAMP '2024-06-01 12:30:00'");

        var binary = (BinaryExpression)expression;
        var literal = (Literal)binary.Right;
        literal.Type.Should().Be(LiteralType.DateTime);
        var value = (DateTimeOffset)literal.Value!;
        value.Offset.Should().Be(TimeSpan.Zero);
        value.UtcDateTime.Should().Be(new DateTime(2024, 6, 1, 12, 30, 0, DateTimeKind.Utc));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_IntervalLiteral_ProducesIntervalFunction()
    {
        var expression = _parser.Parse("created_at >= CURRENT_TIMESTAMP - INTERVAL '7' DAY");

        var binary = (BinaryExpression)expression;
        var subtract = (BinaryExpression)binary.Right;
        var interval = (FunctionCall)subtract.Right;
        interval.FunctionName.Should().Be("INTERVAL");
        interval.Arguments.Should().HaveCount(2);
        ((Literal)interval.Arguments[1]).Value.Should().Be("DAY");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_TimestampLiteralAtMidnightWithoutOffset_Accepted()
    {
        // The exact literal from the issue report. Midnight collapses to a Date
        // literal (existing behavior for offset-bearing midnight timestamps), which
        // still filters correctly — the point is that it no longer 400s.
        var act = () => _parser.Parse("event_date > TIMESTAMP '2024-06-01 00:00:00'");

        act.Should().NotThrow();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_HashDatetimeLiteralWithoutOffset_AcceptedAsUtc()
    {
        // mirror the reference GSR server behaviour — bare date+time literals without an explicit
        // timezone offset (including the #...# hash form) are accepted and treated as UTC
        // instead of being rejected.  The old test ("StillRejected") encoded the wrong behaviour.
        var expression = _parser.Parse("event_date > #2024-06-01T12:30:00#");

        var binary = (BinaryExpression)expression;
        var literal = (Literal)binary.Right;
        literal.Type.Should().Be(LiteralType.DateTime);
        var value = (DateTimeOffset)literal.Value!;
        value.Offset.Should().Be(TimeSpan.Zero);
        value.UtcDateTime.Should().Be(new DateTime(2024, 6, 1, 12, 30, 0, DateTimeKind.Utc));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_TimestampKeywordWithoutOffset_AcceptedAsUtc()
    {
        // Accept TIMESTAMP literals without timezone offsets as UTC, matching
        // the reference GSR server AssumeUniversal behavior.
        var expression = _parser.Parse("event_date > TIMESTAMP '2024-01-01 12:00:00'");

        var binary = (BinaryExpression)expression;
        var literal = (Literal)binary.Right;
        literal.Type.Should().Be(LiteralType.DateTime);
        var value = (DateTimeOffset)literal.Value!;
        value.Offset.Should().Be(TimeSpan.Zero);
        value.UtcDateTime.Should().Be(new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_UnknownFunction_ThrowsArgumentException()
    {
        // the parser allowlist should reject unknown function names before an AST node
        // is created so that future providers cannot inherit the parser's permissiveness.
        var act = () => _parser.Parse("pg_sleep(600) > 0");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*Unknown or unsupported function*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CurrentDate_ReturnsFunctionCall()
    {
        var expression = _parser.Parse("timestamp >= CURRENT_DATE");

        var binary = (BinaryExpression)expression;
        binary.Right.Should().BeOfType<FunctionCall>();

        var function = (FunctionCall)binary.Right;
        function.FunctionName.Should().Be("CURRENT_DATE");
        function.Arguments.Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CastAsType_ReturnsCastFunctionCall()
    {
        var expression = _parser.Parse("CAST(code AS INTEGER) = 5");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        function.FunctionName.Should().Be("CAST");
        function.Arguments.Should().HaveCount(2);
        ((PropertyReference)function.Arguments[0]).PropertyName.Should().Be("code");

        var typeLiteral = (Literal)function.Arguments[1];
        typeLiteral.Type.Should().Be(LiteralType.Text);
        typeLiteral.Value.Should().Be("INTEGER");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CastAsTwoWordType_PreservesFullTypeName()
    {
        var expression = _parser.Parse("CAST(value AS DOUBLE PRECISION) > 1.5");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        function.FunctionName.Should().Be("CAST");
        ((Literal)function.Arguments[1]).Value.Should().Be("DOUBLE PRECISION");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CastMissingAsKeyword_ThrowsArgumentException()
    {
        var act = () => _parser.Parse("CAST(code INTEGER) = 5");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*AS*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CastVarcharWithLength_PreservesLengthInTypeName()
    {
        var expression = _parser.Parse("CAST(objectid AS VARCHAR(20)) LIKE '%'");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        function.FunctionName.Should().Be("CAST");
        ((PropertyReference)function.Arguments[0]).PropertyName.Should().Be("objectid");
        ((Literal)function.Arguments[1]).Value.Should().Be("VARCHAR(20)");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CastCharWithLength_PreservesLengthInTypeName()
    {
        var expression = _parser.Parse("CAST(code AS CHAR(8)) = 'A'");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        ((Literal)function.Arguments[1]).Value.Should().Be("CHAR(8)");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CastDecimalWithPrecisionAndScale_PreservesArguments()
    {
        var expression = _parser.Parse("CAST(value AS DECIMAL(10, 2)) > 1");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        ((Literal)function.Arguments[1]).Value.Should().Be("DECIMAL(10,2)");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CastWithNonIntegerLength_ThrowsArgumentException()
    {
        var act = () => _parser.Parse("CAST(value AS VARCHAR(x)) = '1'");

        act.Should().Throw<ArgumentException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_ExtractYearFrom_MapsToYearFunction()
    {
        var expression = _parser.Parse("EXTRACT(YEAR FROM created) >= 2024");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        function.FunctionName.Should().Be("YEAR");
        function.Arguments.Should().HaveCount(1);
        ((PropertyReference)function.Arguments[0]).PropertyName.Should().Be("created");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_ExtractUnsupportedField_ThrowsArgumentException()
    {
        // MILLENNIUM is a real Postgres field but is intentionally outside the allowlist,
        // so it must still be rejected. (WEEK/DOW/etc. are supported.)
        var act = () => _parser.Parse("EXTRACT(MILLENNIUM FROM created) >= 1");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*Unsupported EXTRACT field*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SubstringFromFor_MapsToSubstringFunction()
    {
        var expression = _parser.Parse("SUBSTRING(name FROM 1 FOR 3) = 'abc'");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        function.FunctionName.Should().Be("SUBSTRING");
        function.Arguments.Should().HaveCount(3);
        ((PropertyReference)function.Arguments[0]).PropertyName.Should().Be("name");
        ((Literal)function.Arguments[1]).Value.Should().Be(1L);
        ((Literal)function.Arguments[2]).Value.Should().Be(3L);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SubstringFromWithoutFor_OmitsLengthArgument()
    {
        var expression = _parser.Parse("SUBSTRING(name FROM 2) = 'b'");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        function.FunctionName.Should().Be("SUBSTRING");
        function.Arguments.Should().HaveCount(2);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SubstringCommaForm_StillSupported()
    {
        var expression = _parser.Parse("SUBSTRING(name, 1, 3) = 'abc'");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        function.FunctionName.Should().Be("SUBSTRING");
        function.Arguments.Should().HaveCount(3);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_PositionIn_MapsToPositionFunction()
    {
        var expression = _parser.Parse("POSITION('x' IN name) > 0");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        function.FunctionName.Should().Be("POSITION");
        function.Arguments.Should().HaveCount(2);
        ((Literal)function.Arguments[0]).Value.Should().Be("x");
        ((PropertyReference)function.Arguments[1]).PropertyName.Should().Be("name");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_GenericFunction_StillUsesCommaArguments()
    {
        var expression = _parser.Parse("UPPER(name) = 'ABC'");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        function.FunctionName.Should().Be("UPPER");
        function.Arguments.Should().HaveCount(1);
    }

    // ------------------------------------------------------------------
    // Extended grammar: LIKE ESCAPE, extra EXTRACT fields, CASE.
    // ------------------------------------------------------------------

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_LikeEscapeClause_ProducesLikeEscapeFunction()
    {
        var expression = _parser.Parse("name LIKE '%50!%%' ESCAPE '!'");

        var function = (FunctionCall)expression;
        function.FunctionName.Should().Be("LIKE_ESCAPE");
        function.Arguments.Should().HaveCount(3);
        ((PropertyReference)function.Arguments[0]).PropertyName.Should().Be("name");
        ((Literal)function.Arguments[1]).Value.Should().Be("%50!%%");
        ((Literal)function.Arguments[2]).Value.Should().Be("!");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NotLikeEscapeClause_ProducesNotLikeEscapeFunction()
    {
        var expression = _parser.Parse("name NOT LIKE 'a!_b' ESCAPE '!'");

        var function = (FunctionCall)expression;
        function.FunctionName.Should().Be("NOT_LIKE_ESCAPE");
        function.Arguments.Should().HaveCount(3);
        ((Literal)function.Arguments[2]).Value.Should().Be("!");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_LikeWithoutEscape_StillProducesBinaryExpression()
    {
        var expression = _parser.Parse("name LIKE 'abc%'");

        var binary = (BinaryExpression)expression;
        binary.Operator.Should().Be(BinaryOperator.Like);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_LikeEscapeMultiCharacter_ThrowsArgumentException()
    {
        var act = () => _parser.Parse("name LIKE 'a' ESCAPE '!!'");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*single-character*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_LikeEscapeNonStringChar_ThrowsArgumentException()
    {
        var act = () => _parser.Parse("name LIKE 'a' ESCAPE 5");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*single-character*");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("DOW")]
    [InlineData("DOY")]
    [InlineData("QUARTER")]
    [InlineData("WEEK")]
    [InlineData("EPOCH")]
    public void Parse_ExtendedExtractField_MapsToPrefixedFunction(string field)
    {
        var expression = _parser.Parse($"EXTRACT({field} FROM created) >= 1");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        function.FunctionName.Should().Be($"EXTRACT_{field}");
        function.Arguments.Should().HaveCount(1);
        ((PropertyReference)function.Arguments[0]).PropertyName.Should().Be("created");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_ExtractTrulyUnsupportedField_StillThrows()
    {
        var act = () => _parser.Parse("EXTRACT(MILLENNIUM FROM created) >= 1");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*Unsupported EXTRACT field*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SearchedCase_ProducesCaseFunctionWithBranchesAndElse()
    {
        var expression = _parser.Parse(
            "CASE WHEN age >= 18 THEN 'adult' WHEN age >= 13 THEN 'teen' ELSE 'child' END = 'adult'");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        function.FunctionName.Should().Be("CASE");
        // 2 WHEN/THEN pairs (4) + ELSE (1) = 5 args (odd => trailing ELSE).
        function.Arguments.Should().HaveCount(5);
        ((BinaryExpression)function.Arguments[0]).Operator.Should().Be(BinaryOperator.GreaterThanOrEqual);
        ((Literal)function.Arguments[1]).Value.Should().Be("adult");
        ((Literal)function.Arguments[4]).Value.Should().Be("child");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SearchedCaseWithoutElse_ProducesEvenArgumentCount()
    {
        var expression = _parser.Parse("CASE WHEN active = TRUE THEN 1 END > 0");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        function.FunctionName.Should().Be("CASE");
        function.Arguments.Should().HaveCount(2); // one WHEN/THEN, no ELSE
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SimpleCase_DesugarsSelectorIntoEqualityConditions()
    {
        var expression = _parser.Parse(
            "CASE status WHEN 'A' THEN 1 WHEN 'B' THEN 2 ELSE 0 END = 1");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        function.FunctionName.Should().Be("CASE");
        function.Arguments.Should().HaveCount(5);

        // Each WHEN value becomes `status = value`.
        var firstCondition = (BinaryExpression)function.Arguments[0];
        firstCondition.Operator.Should().Be(BinaryOperator.Equal);
        ((PropertyReference)firstCondition.Left).PropertyName.Should().Be("status");
        ((Literal)firstCondition.Right).Value.Should().Be("A");
        ((Literal)function.Arguments[1]).Value.Should().Be(1L);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CaseMissingThen_ThrowsArgumentException()
    {
        var act = () => _parser.Parse("CASE WHEN age >= 18 'adult' END = 'adult'");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*THEN*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CaseMissingEnd_ThrowsArgumentException()
    {
        var act = () => _parser.Parse("CASE WHEN age >= 18 THEN 'adult'");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*END*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CaseWithNoBranches_ThrowsArgumentException()
    {
        var act = () => _parser.Parse("CASE ELSE 'x' END = 'x'");

        act.Should().Throw<ArgumentException>();
    }

    // Injection-attempt: a classic tautology / comment payload smuggled through string
    // literals must survive intact inside string Literal nodes (it is the parser's job to
    // keep it a value; the translator binds it as a parameter — proven in the translator
    // injection tests).
    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CaseWithInjectionPayloadInLiterals_KeepsPayloadAsLiteralValues()
    {
        var expression = _parser.Parse(
            "CASE WHEN name = ''' OR 1=1 --' THEN 'x'' ; DROP TABLE features --' ELSE 'safe' END = 'safe'");

        var binary = (BinaryExpression)expression;
        var function = (FunctionCall)binary.Left;
        var condition = (BinaryExpression)function.Arguments[0];
        ((Literal)condition.Right).Value.Should().Be("' OR 1=1 --");
        ((Literal)function.Arguments[1]).Value.Should().Be("x' ; DROP TABLE features --");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("1")]
    [InlineData("'abc'")]
    [InlineData("1 + 2")]
    [InlineData("-1")]
    [InlineData("LOWER('abc')")]
    [InlineData("LENGTH(name)")]
    public void Parse_NonBooleanRootExpression_ThrowsArgumentException(string where)
    {
        var act = () => _parser.Parse(where);

        act.Should().Throw<ArgumentException>();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("1=1 AND 1")]
    [InlineData("1=1 OR 'abc'")]
    [InlineData("1 AND 1=1")]
    [InlineData("NOT 1")]
    [InlineData("NOT 'abc'")]
    [InlineData("NOT (1 + 2)")]
    public void Parse_NonBooleanLogicalOperand_ThrowsArgumentException(string where)
    {
        var act = () => _parser.Parse(where);

        act.Should().Throw<ArgumentException>();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("1 / 0 = 1")]
    [InlineData("1 / 0.0 = 1")]
    [InlineData("1 % 0 = 0")]
    [InlineData("1 / -0 = 1")]
    [InlineData("1 / -(-0) = 1")]
    public void Parse_ZeroDivisor_ThrowsArgumentException(string where)
    {
        var act = () => _parser.Parse(where);

        act.Should().Throw<ArgumentException>();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("name LIKE 123")]
    [InlineData("123 LIKE 'a%'")]
    [InlineData("name NOT LIKE 42")]
    public void Parse_LikeWithNonStringLiteral_ThrowsArgumentException(string where)
    {
        var act = () => _parser.Parse(where);

        act.Should().Throw<ArgumentException>();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("ST_INTERSECTS(geom, other_geom)", typeof(FunctionCall))]
    [InlineData("status = 'open' AND ST_WITHIN(geom, boundary)", typeof(BinaryExpression))]
    [InlineData("CAST(flag AS BOOLEAN)", typeof(FunctionCall))]
    [InlineData("status = 'open' AND CAST(flag AS BOOL)", typeof(BinaryExpression))]
    public void Parse_ValidBooleanSpatialAndCastPredicates_Succeeds(string where, Type expectedRootType)
    {
        var expr = _parser.Parse(where);

        expr.Should().BeOfType(expectedRootType);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("status = 'open' OR NULL", typeof(BinaryExpression))]
    [InlineData("status = 'open' AND NULL", typeof(BinaryExpression))]
    [InlineData("NOT NULL", typeof(UnaryExpression))]
    [InlineData("amount / 1e-29 > 0", typeof(BinaryExpression))]
    public void Parse_NullBooleanOperandAndSmallNonZeroDivisor_Succeeds(string where, Type expectedRootType)
    {
        var expr = _parser.Parse(where);

        expr.Should().BeOfType(expectedRootType);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("CURRENT_TIMESTAMP - INTERVAL '7' DAY < CURRENT_TIMESTAMP", BinaryOperator.LessThan)]
    [InlineData("CURRENT_DATE + INTERVAL '1' DAY >= CURRENT_DATE", BinaryOperator.GreaterThanOrEqual)]
    public void Parse_TimestampIntervalArithmeticComparison_Succeeds(string whereClause, BinaryOperator expectedOperator)
    {
        var expr = _parser.Parse(whereClause);

        expr.Should().BeOfType<BinaryExpression>().Which.Operator.Should().Be(expectedOperator);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_Int64MinValue_ProducesExactLongLiteral()
    {
        var binary = _parser.Parse("number = -9223372036854775808").Should().BeOfType<BinaryExpression>().Subject;
        var literal = binary.Right.Should().BeOfType<Literal>().Subject;

        literal.Value.Should().BeOfType<long>().Which.Should().Be(long.MinValue);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_WholeNumberAboveInt64Max_ProducesExactDecimalLiteral()
    {
        var binary = _parser.Parse("number = 9223372036854775808").Should().BeOfType<BinaryExpression>().Subject;
        var literal = binary.Right.Should().BeOfType<Literal>().Subject;

        literal.Value.Should().BeOfType<decimal>().Which.Should().Be(9223372036854775808m);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_FilterTextExceedingMaxLength_ThrowsArgumentException()
    {
        var filter = "name = '" + new string('a', FilterParserGuard.MaxFilterTextLength) + "'";

        var act = () => _parser.Parse(filter);

        act.Should().Throw<ArgumentException>()
            .WithMessage($"*maximum length of {FilterParserGuard.MaxFilterTextLength}*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_DateLiteralExceedingMaxStringLiteralLength_ThrowsArgumentException()
    {
        var oversized = "d = #" + new string('1', FilterParserGuard.MaxStringLiteralLength + 1) + "#";
        var atLimit = "d = #" + new string('1', FilterParserGuard.MaxStringLiteralLength) + "#";

        var oversizedAct = () => _parser.Parse(oversized);
        oversizedAct.Should().Throw<ArgumentException>()
            .WithMessage($"*maximum string literal length of {FilterParserGuard.MaxStringLiteralLength}*");

        var atLimitAct = () => _parser.Parse(atLimit);
        atLimitAct.Should().Throw<ArgumentException>()
            .Which.Message.Should().NotContain("maximum string literal length");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_DotChainedIdentifierExceedingMaxIdentifierLength_ThrowsArgumentException()
    {
        var segment = new string('a', 60);
        var oversized = string.Join('.', Enumerable.Repeat(segment, 5)) + " = 1";
        var withinLimit = string.Join('.', Enumerable.Repeat(segment, 4)) + " = 1";

        var oversizedAct = () => _parser.Parse(oversized);
        oversizedAct.Should().Throw<ArgumentException>()
            .WithMessage($"*maximum identifier length of {FilterParserGuard.MaxIdentifierLength}*");

        var expression = _parser.Parse(withinLimit).Should().BeOfType<BinaryExpression>().Subject;
        expression.Left.Should().BeOfType<PropertyReference>()
            .Which.PropertyName.Length.Should().Be(243);
    }
}
