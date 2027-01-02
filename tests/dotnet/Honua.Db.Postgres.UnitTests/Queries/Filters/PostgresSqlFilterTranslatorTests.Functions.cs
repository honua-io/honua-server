// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Queries.Filters;

namespace Honua.Db.Postgres.Tests.Queries.Filters;

public partial class PostgresSqlFilterTranslatorTests
{
    [Fact]
    public void Translate_TotalOffsetMinutesOnTimestampOffset_ExtractsOffsetFromStoredText()
    {
        var resource = CreateResource() with
        {
            SchemaFields = [Field("signed", MetadataV2FieldType.TimestampOffset)]
        };
        var expression = new BinaryExpression(
            new FunctionCall("TOTALOFFSETMINUTES", [new PropertyReference("signed")]),
            BinaryOperator.Equal,
            new Literal(330, LiteralType.Number));

        var result = new PostgresSqlFilterTranslator(useJsonAttributes: true)
            .Translate(expression, resource);

        result.Sql.Should().NotContain("EXTRACT(TIMEZONE FROM");
        result.Sql.Should().Contain("\"attributes\" ->> 'signed'");
        result.Sql.Should().Contain("substring(");
        result.Sql.Should().Contain("ELSE NULL END");
        result.Parameters.Should().Equal(330);
    }

    [Theory]
    [InlineData("2026-01-01T00:00:00+05:30", 330)]
    [InlineData("2026-01-01T00:00:00-03:30", -210)]
    [InlineData("2026-01-01T00:00:00Z", 0)]
    public void Translate_TotalOffsetMinutesOnTimestampLiteral_BindsOffsetMinutes(string timestampText, int expectedMinutes)
    {
        var parsed = DateTimeOffset.Parse(timestampText, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
        var expression = new FunctionCall("TOTALOFFSETMINUTES", [new Literal(parsed, LiteralType.DateTime)]);

        var result = new PostgresSqlFilterTranslator(useJsonAttributes: true)
            .Translate(expression, _resource);

        result.Sql.Should().Be("@p0");
        result.Parameters.Should().Equal(expectedMinutes);
    }

    [Theory]
    [InlineData(MetadataV2FieldType.DateTime)]
    [InlineData(MetadataV2FieldType.Date)]
    [InlineData(MetadataV2FieldType.Time)]
    public void Translate_TotalOffsetMinutesOnFieldWithoutOffset_ThrowsArgumentException(MetadataV2FieldType type)
    {
        var resource = CreateResource() with
        {
            SchemaFields = [Field("recorded_at", type)]
        };
        var expression = new FunctionCall("TOTALOFFSETMINUTES", [new PropertyReference("recorded_at")]);

        var act = () => new PostgresSqlFilterTranslator(useJsonAttributes: true)
            .Translate(expression, resource);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Translate_Accenti_PreservesCaseWithoutLower()
    {
        var expression = new BinaryExpression(
            new FunctionCall("ACCENTI", [new PropertyReference("name")]),
            BinaryOperator.Equal,
            new FunctionCall("ACCENTI", [new Literal("Cafe", LiteralType.Text)]));

        var result = _translator.Translate(expression, _resource);

        result.Sql.Should().Be("UNACCENT(\"name\") = UNACCENT(@p0)");
        result.Sql.Should().NotContain("LOWER(");
        result.Parameters.Should().Equal("Cafe");
    }
}
