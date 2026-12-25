// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Cql2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Queries.Filters;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTest]
    public async Task QueryAsync_IncludingNullGeometry_PagesOnlyAuthorizedMatches()
    {
        var reader = CreateReader("points", Reads.OnePass);
        var query = OrderedViewport(0, 0) with { IncludeNullGeometry = true, Limit = 1 };
        var first = await reader.QueryAsync(1, query);
        first.TotalCount.Should().Be(2);
        first.HasMoreResults.Should().BeTrue();
        first.Items.Should().ContainSingle().Which.Id.Should().Be(1);
        (await reader.CountAsync(1, query)).Should().Be(2);

        var last = await reader.QueryAsync(1, query with { Offset = 1 });
        last.Items.Should().ContainSingle().Which.Id.Should().Be(900);
        last.TotalCount.Should().Be(2);
        last.HasMoreResults.Should().BeFalse();

        var restricted = query with { EnforcedSqlFilter = new SqlFragment("\"id\" < @p0", [900L]) };
        (await reader.CountAsync(1, restricted)).Should().Be(1);
        (await reader.QueryAsync(1, restricted)).HasMoreResults.Should().BeFalse();
        (await reader.CountAsync(1, query with { IncludeNullGeometry = false })).Should().Be(1);
    }

    [IntegrationTheory]
    [InlineData(MetadataV2GeometryType.Polygon, 153)]
    [InlineData(MetadataV2GeometryType.LineString, 101)]
    public async Task QueryAsync_QueuedSpatialPredicate_SharesExactMatches(MetadataV2GeometryType type, int count)
    {
        var query = await CreateSpatialQueryAsync(type);
        SetAdmissionPressure(1);

        var expected = await CreateReader("shapes", Reads.PageThenCount).QueryAsync(1, query);
        var actual = await CreateReader("shapes", Reads.OnePass).QueryAsync(1, query);

        AssertSameResult(actual, expected);
        actual.TotalCount.Should().Be(count);
        (await PreparedStatementsAsync()).Should().ContainSingle(sql => sql.Contains(OnePass, StringComparison.Ordinal));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_QueuedSpatialPredicate_RespectsShortAndEmptySecurityFilters()
    {
        var query = await CreateSpatialQueryAsync(MetadataV2GeometryType.Polygon);
        SetAdmissionPressure(1);
        var ordinary = CreateReader("shapes", Reads.PageThenCount);
        var shared = CreateReader("shapes", Reads.OnePass);
        foreach (var count in new[] { 3L, 0L })
        {
            var restricted = query with { EnforcedSqlFilter = new SqlFragment("\"id\" <= @p0", [count]) };
            var actual = await shared.QueryAsync(1, restricted);
            AssertSameResult(actual, await ordinary.QueryAsync(1, restricted));
            actual.TotalCount.Should().Be(count);
            actual.HasMoreResults.Should().BeFalse();
        }

        (await PreparedStatementsAsync()).Should().ContainSingle(sql => sql.Contains(OnePass, StringComparison.Ordinal));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTheory]
    [InlineData(MetadataV2GeometryType.Polygon, 153)]
    [InlineData(MetadataV2GeometryType.LineString, 101)]
    public async Task QueryAsync_QueuedMixedSpatialPage_ChecksLiveTypesOnceAndPreservesMask(MetadataV2GeometryType type, int count)
    {
        var spatial = await CreateSpatialQueryAsync(type);
        var query = spatial with { EnforcedMaskedFields = ["PRIVATE_LABEL"] };
        await fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.shapes ADD COLUMN reading double precision DEFAULT 12.5,
                ADD COLUMN private_label text DEFAULT 'hidden';
            """);
        SetAdmissionPressure(1);
        MetadataV2Field[] fields =
        [
            new() { Name = "reading", Type = MetadataV2FieldType.Double },
            new() { Name = "private_label", Type = MetadataV2FieldType.String }
        ];
        var shared = CreateReader("shapes", Reads.OnePass, fields);
        var ordinary = CreateReader("shapes", Reads.PageThenCount, fields);

        await AssertPageAsync(id => $"point {id}");
        (await PreparedStatementsAsync()).Should().ContainSingle(sql =>
            sql.Contains(OnePass, StringComparison.Ordinal) &&
            sql.Contains("OPERATOR(pg_catalog.<@)", StringComparison.Ordinal) &&
            !sql.Contains("private_label", StringComparison.Ordinal));
        await fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.shapes ALTER COLUMN name TYPE double precision USING id::double precision + 0.5;
            """);
        await AssertPageAsync(id => id + 0.5);
        await AssertPageAsync(id => id + 0.5); // Exercise the rebound one-pass statement after recovery.
        await AssertSessionRestoredAsync();

        async Task AssertPageAsync(Func<long, object> expectedName)
        {
            var result = await shared.QueryAsync(1, query);
            AssertSameResult(result, await ordinary.QueryAsync(1, query));
            result.TotalCount.Should().Be(count);
            result.Items.Should().HaveCount(100).And.OnlyContain(row =>
                !row.Attributes.ContainsKey("private_label") && Equals(row.Attributes["reading"], 12.5) &&
                Equals(row.Attributes["name"], expectedName(row.Id)));
        }
    }

    [IntegrationTest]
    public async Task QueryAsync_QueuedSpatialPredicate_RespectsPlanRestrictions()
    {
        var query = await CreateSpatialQueryAsync(MetadataV2GeometryType.Polygon);
        await CreateReader("shapes", Reads.OnePass).QueryAsync(1, query);
        SetAdmissionPressure(1);
        foreach (var other in new[]
        {
            query with { Offset = 100 },
            query with { Limit = 101 },
            query with { OrderBy = [OrderByClause.Desc("id")] },
            query with { SqlFilter = new SqlFragment("\"id\" < @p0", [230L]) }
        })
        {
            var expected = await CreateReader("shapes", Reads.PageThenCount).QueryAsync(1, other);
            AssertSameResult(await CreateReader("shapes", Reads.OnePass).QueryAsync(1, other), expected);
        }

        _preferSerialSourceSpatialCounts = false;
        await CreateReader("shapes", Reads.OnePass).QueryAsync(1, query);
        (await PreparedStatementsAsync()).Should().NotContain(sql => sql.Contains(OnePass, StringComparison.Ordinal));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task QueryAsync_QueuedSpatialPredicate_OverBudgetRemembersFallback()
    {
        var query = await CreateSpatialQueryAsync(MetadataV2GeometryType.Polygon);
        SetAdmissionPressure(1);
        var extra = PostgresStorageMappedFeatureReader.MaxFirstPageTotalMatches;
        await fixture.ExecuteAsync($"""
            INSERT INTO {_schema}.shapes
                SELECT 1000 + n, 'dense ' || n, ST_MakeEnvelope(10, 1, 11, 2, 4326)
                FROM generate_series(1, {extra}) AS n;
            ANALYZE {_schema}.shapes;
            """);

        var reader = CreateReader("shapes", Reads.OnePass);
        var result = await reader.QueryAsync(1, query);
        result.TotalCount.Should().Be(153 + extra);
        AssertSameResult(await reader.QueryAsync(1, query), result);
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT SUM(generic_plans + custom_plans)::bigint FROM pg_prepared_statements
            WHERE statement LIKE 'SELECT ALL /* honua:first-page-total */%'
            """, connection);
        (await command.ExecuteScalarAsync()).Should().Be(1L);
    }

    private async Task<FeatureQuery> CreateSpatialQueryAsync(MetadataV2GeometryType type)
    {
        _geometryType = type;
        var polygon = type == MetadataV2GeometryType.Polygon;
        var shape = polygon ? "ST_Expand(geom, 0.25)" : "ST_MakeLine(geom, ST_Translate(geom, 0.1, 0.1))";
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.shapes (id bigint PRIMARY KEY, name text NOT NULL, geom geometry(Geometry,4326));
            INSERT INTO {_schema}.shapes SELECT id, name, {shape} FROM {_schema}.points WHERE id <= 250 ORDER BY id DESC;
            CREATE INDEX ON {_schema}.shapes USING gist (geom);
            ANALYZE {_schema}.shapes;
            """);

        // Squares at y = 1 and x = 20 touch the L's inner edges. The circle includes (20, 0).
        var expression = new Cql2Parser().Parse(polygon
            ? "S_INTERSECTS(geometry,POLYGON((-0.5 -0.5,49 -0.5,49 0.75,19.75 0.75,19.75 4,-0.5 4,-0.5 -0.5)))"
            : "ST_Distance(geometry,CAST('SRID=4326;POINT(0 0)','GEOMETRY')) <= 20");
        var context = FilterTranslationContext.FromColumns(
            [new FilterTranslationContext.ContextField("geometry", MetadataV2FieldType.Geometry, IsGeometry: true, IsPrimaryKey: false)],
            primaryKeyName: "id", geometryColumnName: "geometry", wkid: 4326,
            geometryType: polygon ? GeometryType.Polygon : GeometryType.LineString,
            resourceName: "shapes", isGeographic: true);
        var filter = new PostgresSqlFilterTranslator(geometryColumn: "geometry").Translate(expression, context);
        return polygon
            ? OrderedViewport(49, 4) with
            {
                SpatialFilter = null,
                IncludeNullGeometry = true,
                SqlFilter = filter,
                EnforcedSqlFilter = new SqlFragment("\"id\" > @p0", [10L])
            }
            : OrderedViewport(20, 4) with { SqlFilter = filter };
    }
}
