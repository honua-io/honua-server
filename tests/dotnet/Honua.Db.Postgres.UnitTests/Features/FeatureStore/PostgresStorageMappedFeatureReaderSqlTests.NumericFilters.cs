// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Queries.Filters;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFeatureReaderSqlTests
{
    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(MetadataV2FieldType.Integer)]
    [InlineData(MetadataV2FieldType.BigInteger)]
    [InlineData(MetadataV2FieldType.Float)]
    [InlineData(MetadataV2FieldType.Double)]
    public void BuildFeatureSelect_CanonicalNumericFilter_UsesTypedPhysicalColumn(MetadataV2FieldType type)
    {
        var sql = BuildMeasurementSql(type);

        sql.Should().Contain("WHERE ((\"measurement\")::");
        sql.Should().NotContain("NULLIF");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(MetadataV2FieldType.Integer)]
    [InlineData(MetadataV2FieldType.BigInteger)]
    [InlineData(MetadataV2FieldType.Float)]
    [InlineData(MetadataV2FieldType.Double)]
    public void BuildFeatureSelect_CanonicalNumericFilter_JsonbRetainsNumericConversion(MetadataV2FieldType type)
    {
        var sql = BuildMeasurementSql(type, "attributes");

        sql.Should().Contain("NULLIF").And.Contain("->>");
        sql.Should().NotContain("WHERE (\"measurement\" >=");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(MetadataV2FieldType.Double, "integer")]
    [InlineData(MetadataV2FieldType.Integer, "double precision")]
    [InlineData(MetadataV2FieldType.String, "integer")]
    public void BuildFeatureSelect_NumericFilterWithDifferentDeclaredType_RetainsExplicitCast(
        MetadataV2FieldType type, string cast)
    {
        var resource = CreateResource() with
        {
            SchemaFields = [new MetadataV2Field { Name = "measurement", Type = type }]
        };
        var filter = new SqlFragment($"NULLIF(\"attributes\" ->> 'measurement', '')::{cast} >= @p0", [25]);
        var sql = BuildFeatureSelect(CreateReader(resource), new FeatureQuery { SqlFilter = filter });

        sql.Should().Contain("NULLIF").And.Contain($"::{cast} >= $");
    }

    private static string BuildMeasurementSql(MetadataV2FieldType type, string? attributesColumn = null)
    {
        var resource = CreateResource() with
        {
            SchemaFields = [new MetadataV2Field { Name = "measurement", Type = type }]
        };
        var filter = new PostgresSqlFilterTranslator(useJsonAttributes: true).Translate(
            new BinaryExpression(new PropertyReference("measurement"), BinaryOperator.GreaterThanOrEqual,
                new Literal(25, LiteralType.Number)), resource);
        var reader = CreateReader(resource, attributesColumn: attributesColumn);
        return BuildFeatureSelect(reader, new FeatureQuery { SqlFilter = filter });
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildFeatureSelect_CanonicalArrayPredicate_RewritesPhysicalJsonColumn()
    {
        var resource = CreateResource() with
        {
            SchemaFields = [new MetadataV2Field { Name = "tags", Type = MetadataV2FieldType.Json }]
        };
        var filter = new PostgresSqlFilterTranslator(useJsonAttributes: true).Translate(
            new ArrayPredicate(
                ArrayOperator.Contains,
                new PropertyReference("tags"),
                new ArrayLiteral([new Literal("a", LiteralType.Text)])),
            resource);

        var sql = BuildFeatureSelect(CreateReader(resource), new FeatureQuery { SqlFilter = filter });

        sql.Should().Contain("((\"tags\")::jsonb) @> $");
        sql.Should().NotContain("\"attributes\" -> 'tags'");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void BuildFeatureSelect_CanonicalArrayPredicate_JsonbRetainsAttributesAccessor()
    {
        var resource = CreateResource() with
        {
            SchemaFields = [new MetadataV2Field { Name = "tags", Type = MetadataV2FieldType.Json }]
        };
        var filter = new PostgresSqlFilterTranslator(useJsonAttributes: true).Translate(
            new ArrayPredicate(
                ArrayOperator.Contains,
                new PropertyReference("tags"),
                new ArrayLiteral([new Literal("a", LiteralType.Text)])),
            resource);

        var sql = BuildFeatureSelect(CreateReader(resource, attributesColumn: "attributes"), new FeatureQuery { SqlFilter = filter });

        sql.Should().Contain("(\"attributes\" -> 'tags') @> $");
    }
}
