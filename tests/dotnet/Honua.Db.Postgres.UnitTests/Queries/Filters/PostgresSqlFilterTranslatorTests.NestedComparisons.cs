// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.OData;

namespace Honua.Db.Postgres.Tests.Queries.Filters;

public partial class PostgresSqlFilterTranslatorTests
{
    [Theory]
    [InlineData("contains(name,'x') eq true", "(POSITION(@p0 IN \"name\") > @p1) = @p2")]
    [InlineData("startswith(name,'a') eq true", "(POSITION(@p0 IN \"name\") = @p1) = @p2")]
    [InlineData("(age gt 1) eq false", "(\"age\" > @p0) = @p1")]
    [InlineData("true eq (age gt 1)", "@p0 = (\"age\" > @p1)")]
    public void Translate_ODataNestedComparisonPredicates_ParenthesizesInnerComparison(
        string odataFilter, string expectedSql)
    {
        var expression = new ODataFilterParser().Parse(odataFilter);

        var result = _translator.Translate(expression, _resource);

        result.Sql.Should().Be(expectedSql);
    }

    [Fact]
    public void Translate_PredicateOperandsInComparisonsAndNullTests_ParenthesizesInnerPredicates()
    {
        var trueLit = new Literal(true, LiteralType.Boolean);
        var beyond = new BinaryExpression(
            new SpatialDistancePredicate(SpatialOperator.Beyond, new PropertyReference("geom"), new GeometryLiteral([1, 2, 3, 4], 4326, "POINT(1 2)"), new Literal(1000.0, LiteralType.Number)),
            BinaryOperator.Equal,
            trueLit);
        var isNullEq = new BinaryExpression(new UnaryExpression(UnaryOperator.IsNull, new PropertyReference("name")), BinaryOperator.Equal, trueLit);
        var isNotNullEq = new BinaryExpression(new UnaryExpression(UnaryOperator.IsNotNull, new PropertyReference("name")), BinaryOperator.Equal, trueLit);
        var notEq = new BinaryExpression(trueLit, BinaryOperator.Equal, new UnaryExpression(UnaryOperator.Not, new PropertyReference("active")));
        var temporalEq = new BinaryExpression(
            new TemporalPredicate(TemporalOperator.After, new PropertyReference("timestamp"), new Literal(DateTimeOffset.Parse("2026-01-01T00:00:00Z", CultureInfo.InvariantCulture), LiteralType.DateTime)),
            BinaryOperator.Equal,
            trueLit);
        var arrayEq = new BinaryExpression(
            new ArrayPredicate(ArrayOperator.Contains, new PropertyReference("tags"), new ArrayLiteral([new Literal("a", LiteralType.Text)])),
            BinaryOperator.Equal,
            trueLit);
        var isNullNot = new UnaryExpression(UnaryOperator.IsNull, new UnaryExpression(UnaryOperator.Not, new PropertyReference("active")));
        var isNotNullNot = new UnaryExpression(UnaryOperator.IsNotNull, new UnaryExpression(UnaryOperator.Not, new PropertyReference("active")));
        var isNullIsNull = new UnaryExpression(UnaryOperator.IsNull, new UnaryExpression(UnaryOperator.IsNull, new PropertyReference("name")));

        _translator.Translate(beyond, _resource).Sql.Should().StartWith("(ST_Distance(").And.EndWith(" > @p2) = @p3");
        _translator.Translate(isNullEq, _resource).Sql.Should().Be("(\"name\" IS NULL) = @p0");
        _translator.Translate(isNotNullEq, _resource).Sql.Should().Be("(\"name\" IS NOT NULL) = @p0");
        _translator.Translate(notEq, _resource).Sql.Should().Be("@p0 = (NOT (\"active\"))");
        _translator.Translate(temporalEq, _resource).Sql.Should().Be("(\"timestamp\" > @p0) = @p1");
        _translator.Translate(arrayEq, _resource).Sql.Should().Be("(\"tags\"::jsonb @> @p0::jsonb) = @p1");
        _translator.Translate(isNullNot, _resource).Sql.Should().Be("(NOT (\"active\")) IS NULL");
        _translator.Translate(isNotNullNot, _resource).Sql.Should().Be("(NOT (\"active\")) IS NOT NULL");
        _translator.Translate(isNullIsNull, _resource).Sql.Should().Be("(\"name\" IS NULL) IS NULL");
    }
}
