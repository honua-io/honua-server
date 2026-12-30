// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Cql2;
using Honua.Core.Queries.Filters.OData;
using Honua.Db.Postgres.Queries.Filters;
using Honua.TestKit;

namespace Honua.Db.Postgres.Tests.Queries.Filters;

[Collection("Database")]
public sealed class PostgresSqlFilterTranslatorFunctionsIntegrationTests(PostgresFixture fixture)
{
    [Theory]
    [InlineData("totaloffsetminutes(signed) eq 330", new long[] { 1 })]
    [InlineData("totaloffsetminutes(signed) eq -210", new long[] { 2 })]
    [InlineData("totaloffsetminutes(signed) eq 0", new long[] { 3 })]
    [InlineData("totaloffsetminutes(signed) eq -30", new long[] { 5 })]
    public async Task TotalOffsetMinutes_InUtcSession_MatchesStoredOffsets(string odataFilter, long[] expected)
    {
        var filter = new ODataFilterParser().Parse(odataFilter);

        var ids = await SelectAsync(filter);

        ids.Should().Equal(expected);
    }

    [Fact]
    public async Task Accenti_PreservesCaseWhileIgnoringAccents()
    {
        var filter = new Cql2Parser().Parse("ACCENTI(name) = ACCENTI('Cafe')");

        var ids = await SelectAsync(filter);

        ids.Should().Equal(1, 4);
    }

    private async Task<long[]> SelectAsync(FilterExpression filter)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("FilterFunctions");
        try
        {
            await SeedTableAsync(schema);
            var fragment = new PostgresSqlFilterTranslator(useJsonAttributes: true)
                .Translate(filter, CreateResource());

            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using (var tz = connection.CreateCommand())
            {
                tz.CommandText = "SET TIME ZONE 'UTC'";
                await tz.ExecuteNonQueryAsync();
            }

            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT id FROM {schema}.features WHERE {fragment.Sql} ORDER BY id";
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

    private Task SeedTableAsync(string schema) => fixture.ExecuteAsync($"""
        CREATE TABLE {schema}.features (
            id bigint PRIMARY KEY,
            attributes jsonb NOT NULL,
            geometry geometry(Point, 4326)
        );
        INSERT INTO {schema}.features VALUES
            (1, '{{"signed":"2026-01-01T00:00:00+05:30","name":"Café"}}'::jsonb, ST_SetSRID(ST_MakePoint(0, 0), 4326)),
            (2, '{{"signed":"2026-01-01T00:00:00-03:30","name":"café"}}'::jsonb, ST_SetSRID(ST_MakePoint(0, 0), 4326)),
            (3, '{{"signed":"2026-01-01T00:00:00Z","name":"CAFÉ"}}'::jsonb, ST_SetSRID(ST_MakePoint(0, 0), 4326)),
            (4, '{{"signed":null,"name":"Cafe"}}'::jsonb, ST_SetSRID(ST_MakePoint(0, 0), 4326)),
            (5, '{{"signed":"2026-01-01T00:00:00-00:30","name":"Other"}}'::jsonb, ST_SetSRID(ST_MakePoint(0, 0), 4326)),
            (6, '{{"signed":"not-a-timestamp","name":"Bad"}}'::jsonb, ST_SetSRID(ST_MakePoint(0, 0), 4326));
        """);

    private static MetadataV2Object CreateResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata
        {
            Id = "res-filter-functions",
            Name = "events"
        },
        Type = MetadataV2ObjectType.FeatureDataset,
        SchemaFields =
        [
            new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.BigInteger },
            new MetadataV2Field { Name = "signed", Type = MetadataV2FieldType.TimestampOffset },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "geometry", Type = MetadataV2FieldType.Geometry }
        ],
        Spatial = new MetadataV2ObjectSpatial
        {
            GeometryType = MetadataV2GeometryType.Point,
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            PrimaryGeometryField = "geometry"
        }
    };
}
