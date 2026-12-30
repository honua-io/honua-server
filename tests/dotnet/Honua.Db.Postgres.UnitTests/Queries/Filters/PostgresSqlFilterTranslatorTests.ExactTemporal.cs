// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Queries.Filters;

namespace Honua.Db.Postgres.Tests.Queries.Filters;

public partial class PostgresSqlFilterTranslatorTests
{
    [Theory]
    [InlineData(MetadataV2FieldType.DateTime)]
    [InlineData(MetadataV2FieldType.Date)]
    public void Translate_TimestampOffsetComparedToTemporalProperty_ConvertsBothOrdersToEpochSeconds(MetadataV2FieldType otherType)
    {
        var resource = CreateResource() with
        {
            SchemaFields = [Field("ts_offset_col", MetadataV2FieldType.TimestampOffset), Field("other_temporal", otherType)],
        };
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var leftExact = translator.Translate(
            new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.GreaterThan, new PropertyReference("other_temporal")), resource);
        var rightExact = translator.Translate(
            new BinaryExpression(new PropertyReference("other_temporal"), BinaryOperator.LessThan, new PropertyReference("ts_offset_col")), resource);
        leftExact.Sql.Split(" > ").Should().SatisfyRespectively(
            left => left.Should().Contain("regexp_replace("),
            right => right.Should().StartWith("EXTRACT(EPOCH FROM (").And.EndWith("::timestamptz)"));
        rightExact.Sql.Split(" < ").Should().SatisfyRespectively(
            left => left.Should().StartWith("EXTRACT(EPOCH FROM (").And.EndWith("::timestamptz)"),
            right => right.Should().Contain("regexp_replace("));
    }

    [Fact]
    public void Translate_TimestampOffsetInTemporalPropertyList_ConvertsListPropertiesToEpochSeconds()
    {
        var resource = CreateResource() with
        {
            SchemaFields = [Field("ts_offset_col", MetadataV2FieldType.TimestampOffset), Field("dt_col", MetadataV2FieldType.DateTime)],
        };
        var result = new PostgresSqlFilterTranslator(useJsonAttributes: true).Translate(
            new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.In, new ValueList([new PropertyReference("dt_col")])), resource);
        result.Sql.Should().Contain(" IN (EXTRACT(EPOCH FROM (");
    }

    [Theory]
    [InlineData("NOW")]
    [InlineData("CURRENT_TIMESTAMP")]
    [InlineData("CURRENT_DATE")]
    [InlineData("MINDATETIME")]
    [InlineData("MAXDATETIME")]
    public void Translate_TimestampOffsetComparedToTemporalFunction_ConvertsBothOrdersAndInListToEpochSeconds(string functionName)
    {
        var resource = CreateResource() with { SchemaFields = [Field("ts_offset_col", MetadataV2FieldType.TimestampOffset)] };
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var fnCall = new FunctionCall(functionName, []);
        var leftExact = translator.Translate(new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.GreaterThan, fnCall), resource);
        var rightExact = translator.Translate(new BinaryExpression(fnCall, BinaryOperator.LessThan, new PropertyReference("ts_offset_col")), resource);
        var inList = translator.Translate(new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.In, new ValueList([fnCall])), resource);
        leftExact.Sql.Split(" > ")[1].Should().StartWith("EXTRACT(EPOCH FROM (").And.EndWith("::timestamptz)");
        rightExact.Sql.Split(" < ")[0].Should().StartWith("EXTRACT(EPOCH FROM (").And.EndWith("::timestamptz)");
        inList.Sql.Should().Contain(" IN (EXTRACT(EPOCH FROM (");
    }

    [Theory]
    [InlineData("DATE")]
    [InlineData("TIMESTAMP")]
    public void Translate_TimestampOffsetComparedToTemporalCastOrDateFunction_ConvertsToEpochSeconds(string targetType)
    {
        var resource = CreateResource() with
        {
            SchemaFields = [Field("ts_offset_col", MetadataV2FieldType.TimestampOffset), Field("dt_col", MetadataV2FieldType.DateTime)],
        };
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var castCall = new FunctionCall("CAST", [new PropertyReference("dt_col"), new Literal(targetType, LiteralType.Text)]);
        var dateFn = new FunctionCall("DATE", [new PropertyReference("dt_col")]);
        var castResult = translator.Translate(new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.GreaterThan, castCall), resource);
        var dateFnResult = translator.Translate(new BinaryExpression(dateFn, BinaryOperator.LessThan, new PropertyReference("ts_offset_col")), resource);
        castResult.Sql.Split(" > ")[1].Should().StartWith("EXTRACT(EPOCH FROM (").And.EndWith("::timestamptz)");
        dateFnResult.Sql.Split(" < ")[0].Should().StartWith("EXTRACT(EPOCH FROM (").And.EndWith("::timestamptz)");
    }

    [Fact]
    public void Translate_TimestampOffsetComparedToLiteralPlusInterval_ConvertsBothOrdersAndInListToEpochSeconds()
    {
        var resource = CreateResource() with { SchemaFields = [Field("ts_offset_col", MetadataV2FieldType.TimestampOffset)] };
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var shifted = new BinaryExpression(
            new Literal(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), LiteralType.DateTime),
            BinaryOperator.Add,
            new FunctionCall("INTERVAL", [new Literal(1L, LiteralType.Number), new Literal("DAY", LiteralType.Text)]));
        var leftExact = translator.Translate(new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.GreaterThan, shifted), resource);
        var rightExact = translator.Translate(new BinaryExpression(shifted, BinaryOperator.LessThan, new PropertyReference("ts_offset_col")), resource);
        var inList = translator.Translate(new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.In, new ValueList([shifted])), resource);
        leftExact.Sql.Split(" > ")[1].Should().StartWith("EXTRACT(EPOCH FROM ((").And.EndWith("::timestamptz)");
        rightExact.Sql.Split(" < ")[0].Should().StartWith("EXTRACT(EPOCH FROM ((").And.EndWith("::timestamptz)");
        inList.Sql.Should().Contain(" IN (EXTRACT(EPOCH FROM ((");
    }

    [Fact]
    public void Translate_TimestampOffsetSubtractTemporalLiteralOrProperty_SkipsExactTemporalRewriting()
    {
        var resource = CreateResource() with
        {
            SchemaFields = [Field("ts_offset_col", MetadataV2FieldType.TimestampOffset), Field("other_ts", MetadataV2FieldType.TimestampOffset)],
        };
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var litSub = translator.Translate(
            new BinaryExpression(
                new PropertyReference("ts_offset_col"),
                BinaryOperator.Subtract,
                new Literal(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), LiteralType.DateTime)),
            resource);
        var propSub = translator.Translate(
            new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.Subtract, new PropertyReference("other_ts")),
            resource);
        litSub.Sql.Should().NotContain("regexp_replace(").And.Contain("::timestamptz - ");
        propSub.Sql.Should().NotContain("regexp_replace(").And.Contain("::timestamptz - ");
    }

    [Fact]
    public void Translate_TimeComparedToTimeFunctionsAndLiteralPlusInterval_ConvertsBothOrdersAndInListToEpochSeconds()
    {
        var resource = CreateResource() with
        {
            SchemaFields = [Field("time_col", MetadataV2FieldType.Time), Field("dt_col", MetadataV2FieldType.DateTime)],
        };
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var interval = new FunctionCall("INTERVAL", [new Literal(1L, LiteralType.Number), new Literal("HOUR", LiteralType.Text)]);
        FilterExpression[] timeExpressions =
        [
            new FunctionCall("CURRENT_TIME", []),
            new FunctionCall("TIME", [new PropertyReference("dt_col")]),
            new FunctionCall("CAST", [new Literal("12:30:00", LiteralType.Text), new Literal("TIME", LiteralType.Text)]),
            new BinaryExpression(new Literal(new TimeOnly(12, 0), LiteralType.Text), BinaryOperator.Add, interval),
            new BinaryExpression(new PropertyReference("time_col"), BinaryOperator.Add, interval),
        ];

        foreach (var expr in timeExpressions)
        {
            var left = translator.Translate(new BinaryExpression(new PropertyReference("time_col"), BinaryOperator.GreaterThan, expr), resource);
            var right = translator.Translate(new BinaryExpression(expr, BinaryOperator.LessThan, new PropertyReference("time_col")), resource);
            var inList = translator.Translate(new BinaryExpression(new PropertyReference("time_col"), BinaryOperator.In, new ValueList([expr])), resource);
            left.Sql.Split(" > ")[1].Should().StartWith("EXTRACT(EPOCH FROM (").And.EndWith("::time)");
            right.Sql.Split(" < ")[0].Should().StartWith("EXTRACT(EPOCH FROM (").And.EndWith("::time)");
            inList.Sql.Should().Contain(" IN (EXTRACT(EPOCH FROM (");
        }
    }

    [Fact]
    public void Translate_TimestampOffsetComparedToCurrentTimeOrLikeEscapeOrDateDiff_ThrowsArgumentException()
    {
        var resource = CreateResource() with
        {
            SchemaFields =
            [
                Field("ts_offset_col", MetadataV2FieldType.TimestampOffset),
                Field("date_a", MetadataV2FieldType.Date),
                Field("date_b", MetadataV2FieldType.Date),
            ],
        };
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var vsCurrentTime = () => translator.Translate(
            new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.GreaterThan, new FunctionCall("CURRENT_TIME", [])),
            resource);
        var likeEscape = () => translator.Translate(
            new FunctionCall("LIKE_ESCAPE", [new PropertyReference("ts_offset_col"), new Literal("2026%", LiteralType.Text), new Literal("!", LiteralType.Text)]),
            resource);
        var notLikeEscape = () => translator.Translate(
            new FunctionCall("NOT_LIKE_ESCAPE", [new PropertyReference("ts_offset_col"), new Literal("2026%", LiteralType.Text), new Literal("!", LiteralType.Text)]),
            resource);
        var plusDateDiff = () => translator.Translate(
            new BinaryExpression(
                new PropertyReference("ts_offset_col"),
                BinaryOperator.Add,
                new BinaryExpression(new PropertyReference("date_a"), BinaryOperator.Subtract, new PropertyReference("date_b"))),
            resource);
        vsCurrentTime.Should().Throw<ArgumentException>();
        likeEscape.Should().Throw<ArgumentException>();
        notLikeEscape.Should().Throw<ArgumentException>();
        plusDateDiff.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Translate_TimestampOffsetComparedToIntervalArithmetic_ConvertsBothOrdersAndInListToEpochSeconds()
    {
        var resource = CreateResource() with
        {
            SchemaFields = [Field("ts_offset_col", MetadataV2FieldType.TimestampOffset), Field("other_ts", MetadataV2FieldType.TimestampOffset)],
        };
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var shifted = new BinaryExpression(
            new PropertyReference("other_ts"),
            BinaryOperator.Add,
            new FunctionCall("INTERVAL", [new Literal(1L, LiteralType.Number), new Literal("HOUR", LiteralType.Text)]));
        var leftExact = translator.Translate(new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.GreaterThan, shifted), resource);
        var rightExact = translator.Translate(new BinaryExpression(shifted, BinaryOperator.LessThan, new PropertyReference("ts_offset_col")), resource);
        var inList = translator.Translate(new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.In, new ValueList([shifted])), resource);
        leftExact.Sql.Split(" > ")[1].Should().StartWith("EXTRACT(EPOCH FROM ((").And.Contain("::timestamptz + ").And.EndWith("::timestamptz)");
        rightExact.Sql.Split(" < ")[0].Should().StartWith("EXTRACT(EPOCH FROM ((").And.Contain("::timestamptz + ").And.EndWith("::timestamptz)");
        inList.Sql.Should().Contain(" IN (EXTRACT(EPOCH FROM ((");
    }

    [Theory]
    [InlineData(MetadataV2FieldType.TimestampOffset, BinaryOperator.Like, "2026%")]
    [InlineData(MetadataV2FieldType.TimestampOffset, BinaryOperator.NotLike, "2026%")]
    [InlineData(MetadataV2FieldType.TimestampOffset, BinaryOperator.Add, 1L)]
    [InlineData(MetadataV2FieldType.TimestampOffset, BinaryOperator.Multiply, 2L)]
    [InlineData(MetadataV2FieldType.Time, BinaryOperator.Like, "12%")]
    [InlineData(MetadataV2FieldType.Time, BinaryOperator.Add, 1L)]
    public void Translate_ExactTemporalUnsupportedBinaryOperator_ThrowsArgumentException(
        MetadataV2FieldType fieldType, BinaryOperator op, object literalValue)
    {
        var resource = CreateResource() with { SchemaFields = [Field("exact_col", fieldType)] };
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var literalType = literalValue is string ? LiteralType.Text : LiteralType.Number;
        var act = () => translator.Translate(
            new BinaryExpression(new PropertyReference("exact_col"), op, new Literal(literalValue, literalType)), resource);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Translate_TimestampOffsetPlusInterval_SkipsExactTemporalRewriting()
    {
        var resource = CreateResource() with { SchemaFields = [Field("ts_offset_col", MetadataV2FieldType.TimestampOffset)] };
        var interval = new FunctionCall("INTERVAL", [new Literal(1L, LiteralType.Number), new Literal("DAY", LiteralType.Text)]);
        var result = new PostgresSqlFilterTranslator(useJsonAttributes: true).Translate(
            new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.Add, interval), resource);
        result.Sql.Should().NotContain("regexp_replace(").And.Contain("::timestamptz + ").And.Contain("::interval)");
    }

    [Theory]
    [InlineData(MetadataV2FieldType.DateTime)]
    [InlineData(MetadataV2FieldType.Date)]
    [InlineData(MetadataV2FieldType.TimestampOffset)]
    public void Translate_TimeComparedToNonTimeTemporalProperty_ThrowsArgumentException(MetadataV2FieldType otherType)
    {
        var resource = CreateResource() with
        {
            SchemaFields = [Field("time_col", MetadataV2FieldType.Time), Field("other_col", otherType)],
        };
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var leftTime = () => translator.Translate(new BinaryExpression(new PropertyReference("time_col"), BinaryOperator.GreaterThan, new PropertyReference("other_col")), resource);
        var rightTime = () => translator.Translate(new BinaryExpression(new PropertyReference("other_col"), BinaryOperator.LessThan, new PropertyReference("time_col")), resource);
        var inList = () => translator.Translate(new BinaryExpression(new PropertyReference("time_col"), BinaryOperator.In, new ValueList([new PropertyReference("other_col")])), resource);
        leftTime.Should().Throw<ArgumentException>();
        rightTime.Should().Throw<ArgumentException>();
        inList.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("COALESCE")]
    [InlineData("NULLIF")]
    [InlineData("IIF")]
    [InlineData("CASE")]
    public void Translate_TimestampOffsetComparedToConditionalTemporal_ConvertsBothOrdersAndInListToEpochSeconds(string functionName)
    {
        var resource = CreateResource() with
        {
            SchemaFields = [Field("ts_offset_col", MetadataV2FieldType.TimestampOffset), Field("dt_col", MetadataV2FieldType.DateTime)],
        };
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var conditional = Conditional(functionName, new PropertyReference("dt_col"), new FunctionCall("NOW", []));
        var left = translator.Translate(new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.GreaterThan, conditional), resource);
        var right = translator.Translate(new BinaryExpression(conditional, BinaryOperator.LessThan, new PropertyReference("ts_offset_col")), resource);
        var inList = translator.Translate(new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.In, new ValueList([conditional])), resource);
        var difference = () => translator.Translate(new BinaryExpression(new PropertyReference("ts_offset_col"), BinaryOperator.Subtract, conditional), resource);
        left.Sql.Split(" > ")[1].Should().StartWith("EXTRACT(EPOCH FROM (").And.EndWith("::timestamptz)");
        right.Sql.Should().StartWith("EXTRACT(EPOCH FROM (").And.Contain("::timestamptz) < ");
        inList.Sql.Should().Contain(" IN (EXTRACT(EPOCH FROM (");
        difference.Should().NotThrow();
    }

    [Fact]
    public void Translate_TimeComparedToConditional_FollowsConditionalResultType()
    {
        var resource = CreateResource() with
        {
            SchemaFields = [Field("time_col", MetadataV2FieldType.Time), Field("other_time", MetadataV2FieldType.Time), Field("dt_col", MetadataV2FieldType.DateTime)],
        };
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var ofTime = Conditional("COALESCE", new PropertyReference("other_time"), new FunctionCall("CURRENT_TIME", []));
        var ofTimestamp = Conditional("COALESCE", new PropertyReference("dt_col"), new Literal(null, LiteralType.Null));
        var matching = translator.Translate(new BinaryExpression(new PropertyReference("time_col"), BinaryOperator.GreaterThan, ofTime), resource);
        var mismatched = () => translator.Translate(new BinaryExpression(new PropertyReference("time_col"), BinaryOperator.GreaterThan, ofTimestamp), resource);
        matching.Sql.Split(" > ")[1].Should().StartWith("EXTRACT(EPOCH FROM (").And.EndWith("::time)");
        mismatched.Should().Throw<ArgumentException>();
    }

    private static FunctionCall Conditional(string functionName, FilterExpression value, FilterExpression fallback)
    {
        var hasValue = new UnaryExpression(UnaryOperator.IsNotNull, value);
        return new FunctionCall(functionName, functionName is "IIF" or "CASE" ? [hasValue, value, fallback] : [value, fallback]);
    }
}
