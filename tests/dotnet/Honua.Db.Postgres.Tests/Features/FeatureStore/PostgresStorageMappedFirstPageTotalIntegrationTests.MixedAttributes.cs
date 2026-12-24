// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTest]
    public async Task QueryAsync_MixedPolygonPage_PreservesMaskedProjectionAndTotalAcrossTypeChange()
    {
        var reader = await CreateMixedParcelReaderAsync();
        var query = OrderedViewport(49, 2) with
        {
            OutFields = ["label", "reading", "name"],
            EnforcedMaskedFields = ["NAME"],
            EnforcedSqlFilter = new SqlFragment("\"id\" <> @p0", [3L])
        };

        await AssertPageAsync();
        (await PreparedStatementsAsync()).Should().Contain(sql =>
            sql.Contains("OPERATOR(pg_catalog.<@)", StringComparison.Ordinal) &&
            sql.Contains("physical_label", StringComparison.Ordinal));
        await fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.parcels ALTER COLUMN physical_label TYPE timestamptz
            USING CASE WHEN id = 1 THEN TIMESTAMPTZ '2024-03-12 00:00:00.123456+09' END;
            """);
        await AssertPageAsync();
        await AssertPageAsync(); // Rebound statement must still use the JSONB fallback.

        async Task AssertPageAsync()
        {
            var result = await reader.QueryAsync(1, query);
            result.TotalCount.Should().Be(149);
            result.HasMoreResults.Should().BeTrue();
            result.Items.Select(row => row.Id).Should().Equal(Enumerable.Range(1, 101).Where(id => id != 3).Select(id => (long)id));
            result.Items.Should().OnlyContain(row =>
                !row.Attributes.ContainsKey("name") && !row.Attributes.ContainsKey("physical_label"));
            await AssertParcelAttributesAsync(result.Items);
        }
    }

    private async Task<PostgresStorageMappedFeatureReader> CreateMixedParcelReaderAsync()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.parcels AS
            SELECT *, CASE WHEN id = 1 THEN 'park'::text END AS physical_label,
                CASE WHEN id = 2 THEN 12.5::double precision END AS reading
            FROM {_schema}.shapes;
            """);
        return CreateReader("parcels", Reads.OnePass,
            new MetadataV2Field { Name = "label", SourceColumn = "physical_label", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "reading", Type = MetadataV2FieldType.Double });
    }

    private async Task AssertParcelAttributesAsync(IReadOnlyList<Feature> items)
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT jsonb_build_object('label', physical_label, 'reading', reading)::text
            FROM {_schema}.parcels ORDER BY id LIMIT 2
            """, connection);
        await using var rows = await command.ExecuteReaderAsync();
        for (var i = 0; i < 2; i++)
        {
            (await rows.ReadAsync()).Should().BeTrue();
            var expected = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            FeatureAttributeJsonReader.ReadInto(rows.GetString(0), expected);
            items[i].Attributes["label"].Should().Be(expected["label"]);
            items[i].Attributes["reading"].Should().Be(expected["reading"]);
        }
    }

    [IntegrationTest]
    public async Task TryOpenCountedPageAsync_MixedLinePage_VerifiesNativeTypesForStreamingProbe()
    {
        var reader = await CreateMixedRoadReaderAsync();
        var query = OrderedViewport(49, 4) with { Limit = 1000 };
        await using (var page = await reader.TryOpenCountedPageAsync(1, query))
        {
            page!.TotalCount.Should().Be(1250);
            var rows = await page.StreamWithProbeAsync().ToArrayAsync();
            rows.Select(row => row.Id).Should().Equal(Enumerable.Range(1, 1001).Select(id => (long)id));
            rows.Should().OnlyContain(row => (string?)row.Attributes["name"] == "force_custom_plan 2 on");
            rows.Should().OnlyContain(row => row.Geometry != null);
        }

        var sql = await PreparedGeometrySelectAsync();
        sql.Should().Contain("OPERATOR(pg_catalog.<@)");
        sql.Should().Contain("::box3d", "the probe is outside the requested 1,000 features");
    }

    [IntegrationTest]
    public async Task StreamFeaturesAsync_MixedLinePage_ExactLimitDoesNotReserveAProbe()
    {
        var reader = await CreateMixedRoadReaderAsync();
        var query = OrderedViewport(49, 4) with { Limit = 1001 };
        var rows = await reader.StreamFeaturesAsync(1, query).ToArrayAsync();

        rows.Select(row => row.Id).Should().Equal(Enumerable.Range(1, 1001).Select(id => (long)id));
        (await PreparedGeometrySelectAsync()).Should().NotContain("::box3d");
    }

    [IntegrationTheory]
    [InlineData(1000, 1)]
    [InlineData(1001, 0)]
    public async Task QueryPageAsync_MixedLinePage_IncludesBufferedProbeInPageBound(int limit, int expectedPageChecks)
    {
        var reader = await CreateMixedRoadReaderAsync();
        var result = await reader.QueryPageAsync(1, OrderedViewport(49, 4) with { Limit = limit });
        result.HasMoreResults.Should().BeTrue();
        result.Items.Select(row => row.Id).Should().Equal(Enumerable.Range(1, limit).Select(id => (long)id));
        var prepared = await PreparedStatementsAsync();
        prepared.Count(sql => sql.Contains("OPERATOR(pg_catalog.<@)", StringComparison.Ordinal)).Should().Be(expectedPageChecks);
    }

    private async Task<PostgresStorageMappedFeatureReader> CreateMixedRoadReaderAsync()
    {
        await CreateShapesAsync(MetadataV2GeometryType.LineString);
        await fixture.ExecuteAsync($"""
            CREATE VIEW {_schema}.roads AS
            SELECT id + 250 * batch AS id, name, geom, id::double precision AS reading
            FROM {_schema}.shapes CROSS JOIN generate_series(0, 4) AS batches(batch);
            """);
        return CreateReader("roads", Reads.OnePass,
            new MetadataV2Field { Name = "reading", Type = MetadataV2FieldType.Double });
    }
}
