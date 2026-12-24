// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Linq;
using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Moq;

namespace Honua.Core.Tests.Queries.Filters;

public sealed class FilterExpressionServiceParseBoundsTests
{
    // BETWEEN parses to two comparisons joined by AND, so its operands start two levels down.
    private const int BetweenDepth = 2;
    private const int OperandsBeyondLimit = FilterParserGuard.MaxExpressionDepth + 1;
    private const int ValuesBeyondLimit = FilterParserGuard.MaxInListSize + 1;

    private static readonly string TextBeyondLimit = new('a', FilterParserGuard.MaxStringLiteralLength + 1);
    private static readonly string TextAtLimit = new('a', FilterParserGuard.MaxStringLiteralLength);
    // Doubled apostrophes decode to one character each, so these literals decode to exactly
    // the limit, or one past it, while their source text is longer.
    private static readonly string EscapedQuotesBeyondLimit = new('\'', 2 * (FilterParserGuard.MaxStringLiteralLength + 1));
    private static readonly string EscapedQuotesAtLimit = new('\'', 2 * FilterParserGuard.MaxStringLiteralLength);
    private static readonly string TextEndingInEscapedQuoteBeyondLimit = TextAtLimit + "''";
    private static readonly string TextEndingInEscapedQuoteAtLimit = TextAtLimit[1..] + "''";
    private static readonly string NameBeyondLimit = new('a', FilterParserGuard.MaxIdentifierLength + 1);
    private static readonly string NameAtLimit = new('a', FilterParserGuard.MaxIdentifierLength);

    private readonly FilterExpressionService _service = new(Mock.Of<IFilterExpressionTranslator>());

    public static TheoryData<FilterLanguage, string> FlatLogicalSequences => new()
    {
        { FilterLanguage.Cql2Text, string.Join(" AND ", Enumerable.Repeat("name = 'a'", OperandsBeyondLimit)) },
        {
            FilterLanguage.Cql2Json,
            """{"op":"and","args":[""" +
            string.Join(",", Enumerable.Repeat("""{"op":"=","args":[{"property":"name"},"a"]}""", OperandsBeyondLimit)) +
            "]}"
        },
        { FilterLanguage.OData, string.Join(" and ", Enumerable.Repeat("Name eq 'a'", OperandsBeyondLimit)) },
        { FilterLanguage.GeoServicesSql, string.Join(" AND ", Enumerable.Repeat("name = 'a'", OperandsBeyondLimit)) }
    };

    [Trait("Tier", "Fast")]
    [Theory]
    [MemberData(nameof(FlatLogicalSequences))]
    public void Parse_FlatLogicalSequenceBeyondOperandLimit_ReturnsFailure(FilterLanguage language, string filter)
    {
        var result = _service.Parse(language, filter);

        result.IsSuccess.Should().BeFalse();
        result.Expression.Should().BeNull();
        result.ErrorMessage.Should().NotBeNullOrWhiteSpace();
    }

    public static TheoryData<FilterLanguage, string> ArithmeticBeyondNestingLimit => BetweenWithSumOf(FilterParserGuard.MaxExpressionDepth - BetweenDepth + 1);

    public static TheoryData<FilterLanguage, string> ArithmeticAtNestingLimit => BetweenWithSumOf(FilterParserGuard.MaxExpressionDepth - BetweenDepth);

    private static TheoryData<FilterLanguage, string> BetweenWithSumOf(int operands)
    {
        var sum = string.Join('+', Enumerable.Repeat("1", operands));
        return new() { { FilterLanguage.Cql2Text, $"{sum} BETWEEN 1 AND 2" }, { FilterLanguage.GeoServicesSql, $"{sum} BETWEEN 1 AND 2" } };
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [MemberData(nameof(ArithmeticBeyondNestingLimit))]
    public void Parse_BetweenOperandBeyondTheNestingLimit_ReturnsFailure(FilterLanguage language, string filter)
        => _service.Parse(language, filter).IsSuccess.Should().BeFalse();

    [Trait("Tier", "Fast")]
    [Theory]
    [MemberData(nameof(ArithmeticAtNestingLimit))]
    public void Parse_BetweenOperandAtTheNestingLimitOnASmallThreadStack_ReturnsExpression(FilterLanguage language, string filter)
        => SmallStackThread.Run(() => _service.Parse(language, filter)).ErrorMessage.Should().BeNull();

    [UnitTest]
    public void InferStaticExpressionType_SumAtTheNestingLimit_IsANumber()
        => FilterParserGuard.InferStaticExpressionType(SumOf(FilterParserGuard.MaxExpressionDepth)).Should().Be(LiteralType.Number);

    [UnitTest]
    public void InferStaticExpressionType_SumBeyondTheNestingLimit_IsRefused()
    {
        var infer = () => FilterParserGuard.InferStaticExpressionType(SumOf(OperandsBeyondLimit));

        infer.Should().Throw<ArgumentException>().WithMessage($"*maximum nesting depth of {FilterParserGuard.MaxExpressionDepth}*");
    }

    private static FilterExpression SumOf(int operands)
        => Enumerable.Repeat<FilterExpression>(new Literal(1, LiteralType.Number), operands)
            .Aggregate((sum, operand) => new BinaryExpression(sum, BinaryOperator.Add, operand));

    [UnitTest]
    public void Parse_FlatLogicalSequenceWithinDepthLimit_ReturnsExpression()
    {
        var filter = string.Join(" AND ", Enumerable.Repeat("name = 'a'", FilterParserGuard.MaxExpressionDepth - 1));

        var result = _service.Parse(FilterLanguage.GeoServicesSql, filter);

        result.IsSuccess.Should().BeTrue();
        result.Expression.Should().BeOfType<BinaryExpression>();
    }

    public static TheoryData<FilterLanguage, string> StringLiteralsBeyondLimit => new()
    {
        { FilterLanguage.Cql2Text, $"name = '{TextBeyondLimit}'" },
        { FilterLanguage.Cql2Json, $$"""{"op":"=","args":[{"property":"name"},"{{TextBeyondLimit}}"]}""" },
        { FilterLanguage.OData, $"Name eq '{TextBeyondLimit}'" },
        { FilterLanguage.GeoServicesSql, $"name = '{TextBeyondLimit}'" },
        { FilterLanguage.Cql2Text, $"name = '{EscapedQuotesBeyondLimit}'" },
        { FilterLanguage.Cql2Text, $"name = '{TextEndingInEscapedQuoteBeyondLimit}'" },
        { FilterLanguage.OData, $"Name eq '{EscapedQuotesBeyondLimit}'" },
        { FilterLanguage.OData, $"Name eq '{TextEndingInEscapedQuoteBeyondLimit}'" },
        { FilterLanguage.GeoServicesSql, $"name = '{EscapedQuotesBeyondLimit}'" },
        { FilterLanguage.GeoServicesSql, $"name = '{TextEndingInEscapedQuoteBeyondLimit}'" }
    };

    [UnitTheory]
    [MemberData(nameof(StringLiteralsBeyondLimit))]
    public void Parse_StringLiteralBeyondLengthLimit_ReturnsFailure(FilterLanguage language, string filter)
    {
        var result = _service.Parse(language, filter);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("maximum string literal length");
    }

    public static TheoryData<FilterLanguage, string> IdentifiersBeyondLimit => new()
    {
        { FilterLanguage.Cql2Text, $"{NameBeyondLimit} = 'a'" },
        { FilterLanguage.Cql2Json, $$"""{"op":"=","args":[{"property":"{{NameBeyondLimit}}"},"a"]}""" },
        { FilterLanguage.Cql2Json, $$"""{"op":"=","args":[{"op":"{{NameBeyondLimit}}","args":[]},"a"]}""" },
        { FilterLanguage.OData, $"{NameBeyondLimit} eq 'a'" },
        { FilterLanguage.GeoServicesSql, $"{NameBeyondLimit} = 'a'" }
    };

    [UnitTheory]
    [MemberData(nameof(IdentifiersBeyondLimit))]
    public void Parse_IdentifierBeyondLengthLimit_ReturnsFailure(FilterLanguage language, string filter)
    {
        var result = _service.Parse(language, filter);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("maximum identifier length");
    }

    public static TheoryData<FilterLanguage, string> ValueListsBeyondLimit => new()
    {
        { FilterLanguage.Cql2Json, $$"""{"op":"in","args":[{"property":"name"},[{{Values(ValuesBeyondLimit)}}]]}""" },
        { FilterLanguage.Cql2Json, $$"""{"op":"=","args":[{"op":"f","args":[{{Values(ValuesBeyondLimit)}}]},1]}""" },
        { FilterLanguage.OData, $"Name in ({Values(ValuesBeyondLimit)})" },
        { FilterLanguage.OData, $"concat({Values(ValuesBeyondLimit)}) eq '1'" },
        { FilterLanguage.GeoServicesSql, $"name IN ({Values(ValuesBeyondLimit)})" },
        { FilterLanguage.GeoServicesSql, $"CONCAT({Values(ValuesBeyondLimit)}) = '1'" }
    };

    [UnitTheory]
    [MemberData(nameof(ValueListsBeyondLimit))]
    public void Parse_ValueListBeyondSizeLimit_ReturnsFailure(FilterLanguage language, string filter)
    {
        var result = _service.Parse(language, filter);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain(
            $"maximum of {FilterParserGuard.MaxInListSize.ToString(CultureInfo.InvariantCulture)} values");
    }

    public static TheoryData<FilterLanguage, string> InputsAtLimits => new()
    {
        { FilterLanguage.Cql2Json, $$"""{"op":"=","args":[{"property":"name"},"{{TextAtLimit}}"]}""" },
        { FilterLanguage.Cql2Json, $$"""{"op":"=","args":[{"property":"{{NameAtLimit}}"},"a"]}""" },
        { FilterLanguage.GeoServicesSql, $"name IN ({Values(FilterParserGuard.MaxInListSize)})" },
        { FilterLanguage.Cql2Json, $$"""{"op":"in","args":[{"property":"name"},[{{Values(FilterParserGuard.MaxInListSize)}}]]}""" },
        { FilterLanguage.Cql2Json, $$"""{"op":"=","args":[{"op":"f","args":[{{Values(FilterParserGuard.MaxInListSize)}}]},1]}""" },
        { FilterLanguage.Cql2Text, $"A_CONTAINS(tags, ({Values(FilterParserGuard.MaxInListSize)}))" },
        { FilterLanguage.Cql2Text, $"f({Values(FilterParserGuard.MaxInListSize)}) = 1" },
        { FilterLanguage.OData, $"Name eq '{TextAtLimit}'" },
        { FilterLanguage.OData, $"Name eq '{EscapedQuotesAtLimit}'" },
        { FilterLanguage.OData, $"Name eq '{TextEndingInEscapedQuoteAtLimit}'" },
        { FilterLanguage.Cql2Text, $"name = '{TextAtLimit}'" },
        { FilterLanguage.Cql2Text, $"name = '{EscapedQuotesAtLimit}'" },
        { FilterLanguage.Cql2Text, $"name = '{TextEndingInEscapedQuoteAtLimit}'" },
        { FilterLanguage.GeoServicesSql, $"name = '{TextAtLimit}'" },
        { FilterLanguage.GeoServicesSql, $"name = '{EscapedQuotesAtLimit}'" },
        { FilterLanguage.GeoServicesSql, $"name = '{TextEndingInEscapedQuoteAtLimit}'" },
        { FilterLanguage.OData, $"concat({Values(FilterParserGuard.MaxInListSize)}) eq '1'" }
    };

    [UnitTheory]
    [MemberData(nameof(InputsAtLimits))]
    public void Parse_InputAtParserLimits_ReturnsExpression(FilterLanguage language, string filter)
    {
        var result = _service.Parse(language, filter);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Expression.Should().NotBeNull();
    }

    [UnitTest]
    public void Parse_GeoServicesSqlInListsBeyondSharedBudget_ReturnsFailure()
    {
        var half = (FilterParserGuard.MaxInListSize / 2) + 1;
        var filter = $"name IN ({Values(half)}) OR kind IN ({Values(half)})";

        var result = _service.Parse(FilterLanguage.GeoServicesSql, filter);

        result.IsSuccess.Should().BeFalse();
        result.Expression.Should().BeNull();
        result.ErrorMessage.Should().Contain(
            $"maximum of {FilterParserGuard.MaxInListSize.ToString(CultureInfo.InvariantCulture)} values");
    }

    [UnitTest]
    public void Parse_GeoServicesSqlInListsWithinSharedBudget_ReturnsExpression()
    {
        var half = FilterParserGuard.MaxInListSize / 2;
        var filter = $"name IN ({Values(half)}) OR kind IN ({Values(half)})";

        var result = _service.Parse(FilterLanguage.GeoServicesSql, filter);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Expression.Should().NotBeNull();
    }

    private static string Values(int count) => string.Join(",", Enumerable.Repeat("1", count));
}
