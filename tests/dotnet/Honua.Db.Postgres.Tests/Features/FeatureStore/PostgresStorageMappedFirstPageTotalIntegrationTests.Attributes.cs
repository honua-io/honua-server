// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_AliasedPage_ChecksColumnTypesOnce()
    {
        var reader = CreateReader("points", Reads.OnePass,
            new MetadataV2Field { Name = "Label", SourceColumn = "name", Type = MetadataV2FieldType.String });
        var page = await reader.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery { Limit = 100 });

        page.Items.Should().HaveCount(100);
        page.HasMoreResults.Should().BeTrue();
        page.Items[0].AttributesJson.Should().Be("""{"id":1,"name":"point 1","Label":"point 1"}""");
        var sql = (await PreparedStatementsAsync()).Single(statement => statement.Contains("pg_catalog.row_to_json(", StringComparison.Ordinal));
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, VERBOSE, FORMAT JSON) " + sql, connection);
        command.Parameters.AddWithValue(101);
        using var plan = JsonDocument.Parse((string)(await command.ExecuteScalarAsync())!);
        var guard = ColumnTypeGuards(plan.RootElement[0].GetProperty("Plan")).Should().ContainSingle().Subject;
        guard.GetProperty("Actual Loops").GetDouble().Should().Be(1, "column types are constant for the entire page");
        guard.GetProperty("Actual Rows").GetDouble().Should().Be(1);
    }

    private static IEnumerable<JsonElement> ColumnTypeGuards(JsonElement node)
    {
        if (node.TryGetProperty("Output", out var output) && output.ToString().Contains("pg_typeof(", StringComparison.Ordinal))
        {
            yield return node;
        }

        if (node.TryGetProperty("Plans", out var plans))
        {
            foreach (var child in plans.EnumerateArray().SelectMany(ColumnTypeGuards))
            {
                yield return child;
            }
        }
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_ViewWithAliasedDomain_RetainsCanonicalNestedValue()
    {
        await fixture.ExecuteAsync($$"""
            CREATE DOMAIN {{_schema}}.payload AS json NOT NULL;
            CREATE VIEW {{_schema}}.named_points AS
                SELECT id, name, geom, '{"k":1,"k":2,"n":1e3}'::{{_schema}}.payload AS "External Value"
                FROM {{_schema}}.points;
            """);
        await using (var connection = await _source.OpenConnectionAsync())
        await using (var shadow = new NpgsqlCommand(
            """CREATE TEMP TABLE named_points (id bigint, name text, "External Value" text)""", connection))
        {
            await shadow.ExecuteNonQueryAsync();
        }

        var reader = CreateReader("named_points", Reads.OnePass,
            new MetadataV2Field { Name = "data", SourceColumn = "External Value", Type = MetadataV2FieldType.String });

        var page = await reader.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery { Limit = 100 });

        page.Items[0].AttributesJson.Should().Be("""{"id": 1, "data": {"k": 2, "n": 1000}, "name": "point 1"}""");
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_SystemColumn_UsesProjectedValueType()
    {
        var reader = CreateReader("points", Reads.OnePass,
            new MetadataV2Field { Name = "Row", SourceColumn = "ctid", Type = MetadataV2FieldType.String });

        var page = await reader.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery { Limit = 100 });

        using var attributes = JsonDocument.Parse(page.Items[0].AttributesJson!);
        attributes.RootElement.GetProperty("Row").GetString().Should().MatchRegex(@"^\(\d+,\d+\)$");
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_ProjectedCoordinates_TransformsOnceAndPreservesEmptyPoints()
    {
        var reader = CreateReader("points", Reads.OnePass);
        var query = new FeatureQuery
        {
            Limit = 3,
            ObjectIds = [52L, 900L, 901L],
            ExcludeAttributes = true,
            OutputSrid = 32631
        };

        var page = await reader.QueryGeoServicesRawPointPageAsync(1, query);

        page.Items.Select(item => item.Id).Should().Equal(52L, 900L, 901L);
        page.Items[0].X.Should().BeApproximately(277438.2635, 0.001);
        page.Items[0].Y.Should().BeApproximately(110597.9725, 0.001);
        page.Items.Skip(1).Should().OnlyContain(item => item.X == null && item.Y == null);
        var sql = (await PreparedStatementsAsync()).Single(statement => statement.Contains("ST_Transform(", StringComparison.Ordinal));
        sql.Split("ST_Transform(", StringSplitOptions.None).Should().HaveCount(2, "a point needs only one transform");
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_FlatColumns_UsesCompactJsonInCanonicalKeyOrder()
    {
        var reader = CreateReader("points", Reads.OnePass,
            new MetadataV2Field { Name = "A", SourceColumn = "name", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "aa", SourceColumn = "id", Type = MetadataV2FieldType.BigInteger });
        var query = new FeatureQuery { Limit = 1 };
        var point = (await reader.QueryGeoServicesRawPointPageAsync(1, query)).Items.Single();

        point.AttributesJson.Should().Be("""{"A":"point 1","aa":1,"id":1,"name":"point 1"}""");
        var canonical = await reader.QueryGeoServicesRawPointPageAsync(1, query with { PreferRecordPointAttributes = true });
        canonical.Items.Single().AttributesJson.Should().Be("""{"A": "point 1", "aa": 1, "id": 1, "name": "point 1"}""");
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_ScalarColumns_PreservesExponentsPrecisionAndNulls()
    {
        await fixture.ExecuteAsync($$"""
            ALTER TABLE {{_schema}}.points ADD value double precision, ADD exact numeric, ADD missing boolean;
            UPDATE {{_schema}}.points SET value = 1e-10, exact = 12345678901234567890.0012300 WHERE id = 1;
            """);
        var reader = CreateReader("points", Reads.OnePass,
            new MetadataV2Field { Name = "value", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "exact", Type = MetadataV2FieldType.Decimal },
            new MetadataV2Field { Name = "missing", Type = MetadataV2FieldType.Boolean });

        var page = await reader.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery { Limit = 1 });

        page.Items.Single().AttributesJson.Should().Be(
            """{"id":1,"name":"point 1","exact":"12345678901234567890.0012300","value":0.0000000001,"missing":null}""");
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_SourceTypeChangesToJson_RetainsCanonicalNestedValue()
    {
        var reader = CreateReader("repeated_points", Reads.OnePass);
        var query = new FeatureQuery { Limit = 1 };
        await reader.QueryGeoServicesRawPointPageAsync(1, query);
        await fixture.ExecuteAsync($$"""
            ALTER TABLE {{_schema}}.repeated_points ALTER COLUMN name TYPE json USING '{"k":1,"k":2,"n":1e3}'::json;
            """);

        var point = (await reader.QueryGeoServicesRawPointPageAsync(1, query)).Items.Single();

        point.AttributesJson.Should().Be("""{"id": 1, "name": {"k": 2, "n": 1000}}""");
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_WideProjection_BuildsOneRecordAfterMasking()
    {
        var aliases = Enumerable.Range(1, 100).Select(index => new MetadataV2Field
        {
            Name = $"Label {index}",
            SourceColumn = "name",
            Type = MetadataV2FieldType.String
        }).ToArray();
        var reader = CreateReader("points", Reads.OnePass, aliases);
        var query = new FeatureQuery { Limit = 1, Offset = 5, EnforcedMaskedFields = ["label 25"] };

        var page = await reader.QueryGeoServicesRawPointPageAsync(1, query);

        page.HasMoreResults.Should().BeTrue();
        var point = page.Items.Should().ContainSingle().Subject;
        point.Id.Should().Be(6);
        using var attributes = JsonDocument.Parse(point.AttributesJson!);
        attributes.RootElement.EnumerateObject().Should().HaveCount(101);
        attributes.RootElement.GetProperty("Label 100").GetString().Should().Be("point 6");
        attributes.RootElement.TryGetProperty("Label 25", out _).Should().BeFalse();
        (await PreparedStatementsAsync()).Should().Contain(sql => sql.Contains("pg_catalog.row_to_json(", StringComparison.Ordinal));
    }
}
