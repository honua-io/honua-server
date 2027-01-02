// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Queries.Filters;

namespace Honua.Db.Postgres.Tests.Queries.Filters;

public partial class PostgresSqlFilterTranslatorTests
{
    [Fact]
    public void Translate_ArrayContainedByOnJsonField_WithJsonAttributes_ParenthesizesAttributePath()
    {
        var jsonTranslator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var array = new ArrayLiteral([
            new Literal("a", LiteralType.Text),
            new Literal("b", LiteralType.Text),
        ]);
        var predicate = new ArrayPredicate(
            ArrayOperator.ContainedBy,
            new PropertyReference("tags"),
            array);

        var result = jsonTranslator.Translate(predicate, _resource);

        result.Sql.Should().Be("@p0::jsonb @> (\"attributes\" -> 'tags')");
    }

    [Fact]
    public void Translate_ArrayContainsLiteralOnJsonField_WithJsonAttributes_ParenthesizesAttributePath()
    {
        var jsonTranslator = new PostgresSqlFilterTranslator(useJsonAttributes: true);
        var array = new ArrayLiteral([
            new Literal("a", LiteralType.Text),
            new Literal("b", LiteralType.Text),
        ]);
        var predicate = new ArrayPredicate(
            ArrayOperator.Contains,
            array,
            new PropertyReference("tags"));

        var result = jsonTranslator.Translate(predicate, _resource);

        result.Sql.Should().Be("@p0::jsonb @> (\"attributes\" -> 'tags')");
    }

    [Fact]
    public void Translate_TimePropertyFilter_GuardsOmittedSecondsSegment()
    {
        var translator = new PostgresSqlFilterTranslator(useJsonAttributes: true);

        var result = translator.Translate(
            new BinaryExpression(
                new PropertyReference("event_time"),
                BinaryOperator.Equal,
                new Literal(new TimeOnly(12, 30), LiteralType.Text)),
            _resource);

        result.Sql.Should().Contain("COALESCE(NULLIF(split_part(");
        result.Sql.Should().NotContain("':', 3)::numeric");
    }
}
