// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Cql2;
using Honua.Core.Queries.Filters.GeoServicesSql;
using Honua.Db.Postgres.Queries.Filters;
using Honua.TestKit;

namespace Honua.Db.Postgres.Tests.Queries.Filters;

[Collection("Database")]
public sealed class PostgresSqlFilterTranslatorBigIntBoundsIntegrationTests(PostgresFixture fixture)
{
    [Theory]
    [InlineData("cql2", "number = -9223372036854775808", new long[] { 1 })]
    [InlineData("cql2", "number <= -9223372036854775808", new long[] { 1 })]
    [InlineData("cql2", "number > -9223372036854775808", new long[] { 2, 3, 4 })]
    [InlineData("cql2", "number <> -9223372036854775808", new long[] { 2, 3, 4 })]
    [InlineData("cql2", "number = 9223372036854775808", new long[] { })]
    [InlineData("cql2", "number = -9223372036854775809", new long[] { })]
    [InlineData("sql", "number = -9223372036854775808", new long[] { 1 })]
    [InlineData("sql", "number <= -9223372036854775808", new long[] { 1 })]
    [InlineData("sql", "number > -9223372036854775808", new long[] { 2, 3, 4 })]
    [InlineData("sql", "number <> -9223372036854775808", new long[] { 2, 3, 4 })]
    [InlineData("sql", "number = 9223372036854775808", new long[] { })]
    [InlineData("sql", "number = -9223372036854775809", new long[] { })]
    public async Task BigIntBoundaryComparisons_MatchExactRows(string language, string text, long[] expected)
    {
        FilterExpression filter = language == "cql2"
            ? new Cql2Parser().Parse(text)
            : new GeoServicesSqlParser().Parse(text);

        var ids = await SelectAsync(filter);

        ids.Should().Equal(expected);
    }

    private async Task<long[]> SelectAsync(FilterExpression filter)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("BigIntBounds");
        try
        {
            await fixture.ExecuteAsync($"""
                CREATE TABLE {schema}.features (
                    objectid bigint PRIMARY KEY,
                    number bigint NOT NULL,
                    geom geometry(Point, 4326)
                );
                INSERT INTO {schema}.features VALUES
                    (1, -9223372036854775808, ST_SetSRID(ST_MakePoint(0, 0), 4326)),
                    (2, -9223372036854775807, ST_SetSRID(ST_MakePoint(0, 0), 4326)),
                    (3, 9223372036854775806, ST_SetSRID(ST_MakePoint(0, 0), 4326)),
                    (4, 9223372036854775807, ST_SetSRID(ST_MakePoint(0, 0), 4326));
                """);

            var context = FilterTranslationContext.FromColumns(
                [
                    new FilterTranslationContext.ContextField("objectid", MetadataV2FieldType.BigInteger, IsGeometry: false, IsPrimaryKey: true),
                    new FilterTranslationContext.ContextField("number", MetadataV2FieldType.BigInteger, IsGeometry: false, IsPrimaryKey: false),
                    new FilterTranslationContext.ContextField("geom", MetadataV2FieldType.Geometry, IsGeometry: true, IsPrimaryKey: false)
                ],
                primaryKeyName: "objectid",
                geometryColumnName: "geom",
                wkid: 4326,
                geometryType: GeometryType.Point,
                resourceName: "numbers",
                isGeographic: true);
            var fragment = new PostgresSqlFilterTranslator(geometryColumn: "geom").Translate(filter, context);

            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT objectid FROM {schema}.features WHERE {fragment.Sql} ORDER BY objectid";
            for (var i = 0; i < fragment.Parameters.Count; i++)
            {
                command.Parameters.AddWithValue($"p{i}", fragment.Parameters[i]!);
            }

            var ids = new List<long>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                ids.Add(reader.GetInt64(0));
            }

            return [.. ids];
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }
}
