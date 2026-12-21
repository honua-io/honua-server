// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTest]
    public async Task CountAsync_FixedSridColumn_RechecksBoundsAndDetectsRelaxedTypmod()
    {
        SetAdmissionPressure(1);
        _geometryType = MetadataV2GeometryType.LineString;
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.lines (id bigint, name text, geom geometry(LineString, 4326));
            INSERT INTO {_schema}.lines VALUES
                (1, 'inside', ST_GeomFromText('LINESTRING(0 0,1 1)', 4326)),
                (2, 'touch', ST_GeomFromText('LINESTRING(2.5 2.5,3 3)', 4326)),
                (3, 'box only', ST_GeomFromText('LINESTRING(2.4 3,3 2.4)', 4326)),
                (4, 'rounded', ST_GeomFromText('LINESTRING(2.500000001 1,2.500000001 2)', 4326)),
                (5, 'empty', ST_GeomFromText('LINESTRING EMPTY', 4326)),
                (6, 'missing', NULL);
            """);
        var reader = CreateReader("lines", Reads.OnePass);
        var query = OrderedViewport(2, 2);
        (await reader.CountAsync(1, query)).Should().Be(2);
        (await PreparedStatementsAsync()).Should().Contain(sql =>
            sql.Contains("COUNT(*)", StringComparison.Ordinal) &&
            sql.Contains("OR ST_Intersects(", StringComparison.Ordinal) &&
            sql.Contains(" && ST_MakeEnvelope(", StringComparison.Ordinal));

        // After DDL a sequential scan must still raise the mixed-SRID error
        // even for a row outside the viewport.
        await fixture.ExecuteAsync($"""
            ALTER TABLE {_schema}.lines ALTER COLUMN geom TYPE geometry;
            INSERT INTO {_schema}.lines VALUES (7, 'other', ST_GeomFromText('LINESTRING(4 4,5 5)', 3857));
            """);
        await AssertMixedSridErrorAsync(reader);
    }

    [IntegrationTest]
    public async Task CountAsync_FixedPolygonColumn_HandlesHolesAndNonFiniteComponents()
    {
        SetAdmissionPressure(1);
        _geometryType = MetadataV2GeometryType.Polygon;
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.areas (id bigint, name text, geom geometry(Polygon, 4326));
            INSERT INTO {_schema}.areas VALUES
                (1, 'inside', ST_MakeEnvelope(0, 0, 1, 1, 4326)),
                (2, 'hole', ST_GeomFromText('POLYGON((-2 -2,4 -2,4 4,-2 4,-2 -2),(-1 -1,-1 3,3 3,3 -1,-1 -1))', 4326)),
                (3, 'empty', ST_GeomFromText('POLYGON EMPTY', 4326)),
                (4, 'missing', NULL);
            """);
        var reader = CreateReader("areas", Reads.OnePass);
        (await reader.CountAsync(1, OrderedViewport(2, 2))).Should().Be(1);
        await fixture.ExecuteAsync($"""
            INSERT INTO {_schema}.areas VALUES (5, 'bad hole', ST_GeomFromText(
                'POLYGON((0 0,2 0,2 2,0 2,0 0),(0.5 0.5,0.5 1.5,NaN NaN,1.5 0.5,0.5 0.5))', 4326));
            """);
        await AssertNonFiniteCountAsync("areas", "WHEN 'POLYGON' THEN ST_Perimeter(");
    }

    [IntegrationTest]
    public async Task CountAsync_FixedButDifferentSrid_RetainsPostgisError()
    {
        SetAdmissionPressure(1);
        _geometryType = MetadataV2GeometryType.LineString;
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.lines (id bigint, name text, geom geometry(LineString, 3857));
            INSERT INTO {_schema}.lines VALUES (1, 'other', ST_GeomFromText('LINESTRING(4 4,5 5)', 3857));
            """);
        await AssertMixedSridErrorAsync(CreateReader("lines", Reads.OnePass));
    }

    [IntegrationTest]
    public async Task CountAsync_RectangleInterior_RechecksEdgesHolesAndRoundedBoxes()
    {
        _geometryType = MetadataV2GeometryType.Polygon;
        await fixture.ExecuteAsync($"""
            CREATE VIEW {_schema}.areas AS
            SELECT id::bigint AS id, 'area' AS name, ST_GeomFromText(wkt, 4326) AS geom FROM (VALUES
                (1, 'POLYGON((0 0,1 0,1 1,0 1,0 0))'),
                (2, 'LINESTRING(-1 1,4 1)'),
                (3, 'LINESTRING(2.5 2.5,3 3)'),
                (4, 'LINESTRING(2.500000001 1,2.500000001 2)'),
                (5, 'LINESTRING(-0.500000001 1,-0.500000001 2)'),
                (6, 'POLYGON((-2 -2,4 -2,4 4,-2 4,-2 -2),(-1 -1,-1 3,3 3,3 -1,-1 -1))'),
                (7, 'LINESTRING(2.4 3,3 2.4)'),
                (8, 'POLYGON EMPTY'),
                (9, NULL)
            ) AS lines(id, wkt);
            """);
        var reader = CreateReader("areas", Reads.OnePass);
        var query = OrderedViewport(2, 2);
        (await reader.CountAsync(1, query)).Should().Be(3);
        var ids = new List<long>();
        await foreach (var feature in reader.StreamFeaturesAsync(1, query))
        {
            ids.Add(feature.Id);
        }
        ids.Should().Equal(1L, 2L, 3L);
        var statements = await PreparedStatementsAsync();
        var optimized = statements.Single(statement => statement.Contains(" @ ST_MakeEnvelope(", StringComparison.Ordinal));
        optimized.Should().Contain("COUNT(*)").And.Contain("OR ST_Intersects(");
    }

    [IntegrationTest]
    public async Task CountAsync_InteriorWithMismatchedSrid_RetainsPostgisError()
    {
        _geometryType = MetadataV2GeometryType.LineString;
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.lines AS
            SELECT 1 AS id, 'other' AS name, ST_GeomFromText('LINESTRING(0 0,1 1)', 3857) AS geom;
            """);
        await AssertMixedSridErrorAsync(CreateReader("lines", Reads.OnePass));
    }

    [IntegrationTest]
    public async Task CountAsync_DisjointMismatchedSridWithoutIndex_RetainsPostgisError()
    {
        _geometryType = MetadataV2GeometryType.LineString;
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.lines AS
            SELECT 1 AS id, 'other' AS name, ST_GeomFromText('LINESTRING(4 4,5 5)', 3857) AS geom;
            """);
        await AssertMixedSridErrorAsync(CreateReader("lines", Reads.OnePass));
    }

    [IntegrationTest]
    public async Task CountAsync_MixedSridWithGist_MatchesIntersectionOutsideAndInsideViewport()
    {
        _geometryType = MetadataV2GeometryType.LineString;
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.lines (id bigint, name text, geom geometry);
            INSERT INTO {_schema}.lines VALUES
                (1, 'local', ST_GeomFromText('LINESTRING(0 0,1 1)', 4326)),
                (2, 'other', ST_GeomFromText('LINESTRING(4 4,5 5)', 3857));
            CREATE INDEX ON {_schema}.lines USING gist (geom);
            ANALYZE {_schema}.lines;
            """);
        // This fixture uses one private backend. A sequential scan would visit the
        // disjoint row and raise a mixed-SRID error before checking its bounds.
        await DisableSequentialScanAsync();

        var reader = CreateReader("lines", Reads.OnePass);
        var query = OrderedViewport(2, 2);
        var original = await reader.CountAsync(1, query with { Offset = 1 });
        original.Should().Be(1);
        (await reader.CountAsync(1, query)).Should().Be(original);
        (await PreparedStatementsAsync()).Should().Contain(sql =>
            sql.Contains(" @ ST_MakeEnvelope(", StringComparison.Ordinal) &&
            sql.Contains("OR ST_Intersects(", StringComparison.Ordinal));

        await fixture.ExecuteAsync($"UPDATE {_schema}.lines SET geom = ST_Translate(geom, -4, -4) WHERE id = 2");
        await AssertMixedSridErrorAsync(reader);
    }

    private async Task DisableSequentialScanAsync()
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var setting = new NpgsqlCommand("SET enable_seqscan = off", connection);
        await setting.ExecuteNonQueryAsync();
    }

    private static async Task AssertMixedSridErrorAsync(PostgresStorageMappedFeatureReader reader)
    {
        var query = OrderedViewport(2, 2);
        Func<Task> original = () => reader.CountAsync(1, query with { Offset = 1 });
        var expected = (await original.Should().ThrowAsync<PostgresException>()).Which;
        expected.MessageText.Should().ContainEquivalentOf("mixed SRID");
        await AssertMatchingErrorAsync(() => reader.CountAsync(1, query), expected);
    }

    private static async Task AssertMatchingErrorAsync(Func<Task> count, PostgresException expected)
    {
        var actual = (await count.Should().ThrowAsync<PostgresException>()).Which;
        actual.SqlState.Should().Be(expected.SqlState);
        actual.MessageText.Should().Be(expected.MessageText);
    }

    [IntegrationTest]
    public async Task CountAsync_LineWithNonFiniteEndpoint_MatchesSequentialIntersection()
    {
        await CreateNonFiniteEndpointAsync();
        await AssertEndpointCountAsync();

        await fixture.ExecuteAsync($"""
            UPDATE {_schema}.lines SET geom = ST_GeomFromText('LINESTRING(NaN NaN,NaN NaN)', 4326) WHERE id = 2;
            """);
        await AssertNonFiniteCountAsync("lines", "WHEN 'LINESTRING' THEN ST_Length(");
    }

    [IntegrationTest]
    public async Task CountAsync_LineWithNonFiniteEndpointAndGist_MatchesIndexedIntersection()
    {
        await CreateNonFiniteEndpointAsync();
        await fixture.ExecuteAsync($"""
            CREATE INDEX ON {_schema}.lines USING gist (geom);
            ANALYZE {_schema}.lines;
            """);
        await DisableSequentialScanAsync();

        await AssertEndpointCountAsync();
    }

    private async Task CreateNonFiniteEndpointAsync()
    {
        _geometryType = MetadataV2GeometryType.LineString;
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.lines (id bigint, name text, geom geometry(LineString, 4326));
            INSERT INTO {_schema}.lines VALUES
                (1, 'inside', ST_GeomFromText('LINESTRING(0 0,1 1)', 4326)),
                (2, 'nonfinite', ST_GeomFromText('LINESTRING(1 1,NaN NaN)', 4326));
            """);
    }

    private async Task AssertEndpointCountAsync()
    {
        const string measure = "WHEN 'LINESTRING' THEN ST_Length(";
        await AssertNonFiniteCountAsync("lines", measure);
        SetAdmissionPressure(1);
        await AssertNonFiniteCountAsync("lines", measure);
    }

    [IntegrationTest]
    public async Task CountAsync_InteriorWithNonFiniteLine_UsesPostgisIntersection()
    {
        _geometryType = MetadataV2GeometryType.LineString;
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.lines AS
            SELECT 1 AS id, 'bad' AS name, ST_GeomFromText('LINESTRING(NaN NaN,1 1)', 4326) AS geom;
            """);
        await AssertNonFiniteCountAsync("lines", "WHEN 'LINESTRING' THEN ST_Length(");
    }

    [IntegrationTest]
    public async Task CountAsync_InteriorWithNonFinitePolygonHole_UsesPostgisIntersection()
    {
        _geometryType = MetadataV2GeometryType.Polygon;
        await fixture.ExecuteAsync($"""
            CREATE TABLE {_schema}.areas AS
            SELECT 1 AS id, 'bad hole' AS name, ST_GeomFromText(
                'POLYGON((0 0,2 0,2 2,0 2,0 0),(0.5 0.5,0.5 1.5,NaN NaN,1.5 0.5,0.5 0.5))', 4326) AS geom;
            """);
        await using (var connection = await _source.OpenConnectionAsync())
        {
            await using var guard = new NpgsqlCommand($"""
                SELECT (geom @ ST_MakeEnvelope(0, 0, 2, 2, 4326)) AND ST_Perimeter(geom) = 'NaN'::float8
                FROM {_schema}.areas
                """, connection);
            (await guard.ExecuteScalarAsync()).Should().Be(true, "the hole must make the perimeter non-finite inside a finite box");
        }

        await AssertNonFiniteCountAsync("areas", "WHEN 'POLYGON' THEN ST_Perimeter(");
    }

    private async Task AssertNonFiniteCountAsync(string table, string measure)
    {
        var reader = CreateReader(table, Reads.OnePass);
        // Different GEOS versions can reject the NaN or return a result.
        // Compare with the unoptimized predicate on this same database.
        var query = OrderedViewport(2, 2);
        long expected;
        try
        {
            expected = await reader.CountAsync(1, query with { Offset = 1 });
        }
        catch (PostgresException ex)
        {
            await AssertMatchingErrorAsync(() => reader.CountAsync(1, query), ex);
            return;
        }

        (await reader.CountAsync(1, query)).Should().Be(expected);
        (await PreparedStatementsAsync()).Should().Contain(sql =>
            sql.Contains(measure, StringComparison.Ordinal) && sql.Contains("OR ST_Intersects(", StringComparison.Ordinal));
    }

    [IntegrationTest]
    public async Task CountAsync_NoRepresentableInterior_UsesOnlyFullIntersection()
    {
        await CreateShapesAsync(MetadataV2GeometryType.Polygon);
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = OrderedViewport(2, 2);
        var filter = query.SpatialFilter!.Value with { EnvelopeMinX = -0.01, EnvelopeMaxX = -0.00999999999 };
        (await reader.CountAsync(1, query with { SpatialFilter = filter })).Should().Be(3);
        (await PreparedStatementsAsync()).Should().NotContain(sql => sql.Contains(" @ ST_MakeEnvelope(", StringComparison.Ordinal));
    }
}
