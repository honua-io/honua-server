// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Db.Postgres.Queries.Filters;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Queries.Filters;

[global::Xunit.Trait("Tier", "Fast")]
public class EmptyTextLiteralTranslationTests
{
    private static readonly MetadataV2Object Resource = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "Parcels" },
        Type = MetadataV2ObjectType.Table,
        SchemaFields = [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }],
    };

    [Fact]
    public void Translate_FesEmptyLiteral_BindsEmptyText()
        => AssertComparesWithEmptyText(Fes20Parser.ParseFilter("""
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:PropertyIsNotEqualTo>
                <fes:ValueReference>name</fes:ValueReference>
                <fes:Literal></fes:Literal>
              </fes:PropertyIsNotEqualTo>
            </fes:Filter>
            """));

    [Theory]
    [InlineData(FilterLanguage.Cql2Text, "name <> ''")]
    [InlineData(FilterLanguage.Cql2Json, """{"op":"<>","args":[{"property":"name"},""]}""")]
    [InlineData(FilterLanguage.OData, "name ne ''")]
    [InlineData(FilterLanguage.GeoServicesSql, "name <> ''")]
    public void Translate_EmptyLiteralInOtherFilterLanguages_BindsEmptyText(FilterLanguage language, string filter)
    {
        var result = new FilterExpressionService(Substitute.For<IFilterExpressionTranslator>()).Parse(language, filter);

        AssertComparesWithEmptyText(result.Expression!);
    }

    private static void AssertComparesWithEmptyText(FilterExpression expression)
    {
        var sql = new PostgresSqlFilterTranslator(useJsonAttributes: true)
            .Translate(FilterExpressionNormalizer.Normalize(expression, Resource), Resource);

        sql.Parameters.Should().Contain(string.Empty);
        sql.Sql.Should().NotMatchRegex("(=|<>) NULL");
    }
}
