// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;
using static Honua.Db.Postgres.Tests.Features.SpatialAnalytics.SpatialAnalyticsReadPolicyTestData;

namespace Honua.Db.Postgres.Tests.Features.SpatialAnalytics;

[Collection("Database")]
public sealed class SpatialJoinPlanTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const int Wgs84 = 4326;
    private const int WebMercator = 3857;
    private const int ProjectedJoinLayerId = 11;
    private const double SearchMeters = 250_000;
    private string _schema = null!;

    // Targets sit next to each pole, on both sides of the antimeridian and in mid-latitudes; join points cover
    // every whole degree.
    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaAsync(nameof(SpatialJoinPlanTests));
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.features (
                objectid bigserial PRIMARY KEY, layer_id integer NOT NULL, attributes jsonb NOT NULL DEFAULT '{}', geometry geometry);
            CREATE INDEX idx_features_geometry ON {{_schema}}.features USING gist (geometry);
            CREATE INDEX idx_features_geography ON {{_schema}}.features
                USING gist ((ST_Transform(geometry, {{Wgs84}})::geography));
            INSERT INTO {{_schema}}.features (layer_id, geometry)
                SELECT {{TargetLayerId}}, ST_SetSRID(ST_MakePoint(lon, lat), {{Wgs84}})
                FROM (VALUES (12.5, 89.5), (-60.5, -89.5), (179.9, 0.5), (-179.9, 0.5), (179.9, 65.5), (10.5, 45.5)) t(lon, lat);
            INSERT INTO {{_schema}}.features (layer_id, geometry)
                SELECT {{JoinLayerId}}, ST_SetSRID(ST_MakePoint(lon, lat), {{Wgs84}})
                FROM generate_series(-180, 179) lon, generate_series(-89, 89) lat;
            INSERT INTO {{_schema}}.features (layer_id, geometry)
                SELECT {{ProjectedJoinLayerId}}, ST_Transform(ST_SetSRID(ST_MakeEnvelope(lon, lat, lon + 1, lat + 1), {{Wgs84}}), {{WebMercator}})
                FROM generate_series(-180, 179, 5) lon, generate_series(-80, 80, 5) lat;
            ANALYZE {{_schema}}.features;
            """);
    }

    public Task DisposeAsync() => fixture.DropSchemaAsync(_schema);

    [IntegrationTest]
    public async Task BuildSpatialJoinQuery_WithinDistanceOfAGeographicLayer_UsesTheGeographyIndex()
    {
        var plan = await ReadPlanAsync("EXPLAIN (FORMAT JSON) ", WithinDistance());

        plan.Should().Contain("idx_features_geography");
    }

    [IntegrationTest]
    public async Task BuildSpatialJoinQuery_WithinDistanceNearPolesAndAntimeridian_MatchesAnUnindexedSearch()
    {
        var counts = await MatchCountsAsync(WithinDistance());

        var expected = await UnindexedWithinDistanceCountsAsync();
        counts.Should().Equal(expected);
        counts.Take(5).Should().OnlyContain(count => count > 0);
    }

    [IntegrationTest]
    public async Task BuildSpatialJoinQuery_LayersInDifferentSpatialReferences_ReprojectsTheJoinLayerOnce()
    {
        var join = Join() with { JoinLayerId = ProjectedJoinLayerId, JoinLayerSrid = WebMercator };

        using var plan = JsonDocument.Parse(await ReadPlanAsync("EXPLAIN (ANALYZE, FORMAT JSON) ", join));

        var joinSource = PlanNodes(plan.RootElement[0].GetProperty("Plan"))
            .Single(node => node.TryGetProperty("Subplan Name", out var name) && name.GetString() == "CTE join_src");
        joinSource.GetProperty("Actual Loops").GetInt32().Should().Be(1);
        (await MatchCountsAsync(join)).Should().Equal(await UnindexedIntersectsCountsAsync());
    }

    [IntegrationTheory]
    [InlineData(SpatialJoinPredicate.Intersects, "ST_Intersects(t.geometry, j.geometry)", 1L)]
    [InlineData(SpatialJoinPredicate.JoinContainsTarget, "ST_Contains(j.geometry, t.geometry)", 1L)]
    [InlineData(SpatialJoinPredicate.TargetContainsJoin, "ST_Contains(t.geometry, j.geometry)", 0L)]
    [InlineData(SpatialJoinPredicate.DWithin, "ST_Distance(t.geometry::geography, j.geometry::geography) <= 100", 1L)]
    public async Task BuildSpatialJoinQuery_PointTargetInsidePolygonJoin_MatchesSqlForEveryRelation(
        SpatialJoinPredicate predicate, string sqlPredicate, long expectedCount)
    {
        const int pointTargetLayer = 20;
        const int polygonJoinLayer = 21;
        await SeedPointInPolygonAsync(pointTargetLayer, polygonJoinLayer);

        var join = new SpatialJoinQuery
        {
            JoinLayerId = polygonJoinLayer,
            JoinLayerSrid = Wgs84,
            Predicate = predicate,
            DistanceMeters = predicate == SpatialJoinPredicate.DWithin ? 100 : null,
            MaxInputFeatures = 100,
        };

        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        var actual = await ReadSpatialJoinCountsAsync(connection, pointTargetLayer, join);
        await using var sqlCheck = connection.CreateCommand();
        sqlCheck.CommandText = $"""
            SELECT (SELECT count(*) FROM {_schema}.features j WHERE j.layer_id = {polygonJoinLayer} AND {sqlPredicate}) AS matches
            FROM {_schema}.features t WHERE t.layer_id = {pointTargetLayer} ORDER BY t.objectid
            """;
        var expected = await ReadCountsAsync(sqlCheck, "matches");
        actual.Should().Equal(expected);
        actual.Should().Equal(expectedCount);
    }

    private Task SeedPointInPolygonAsync(int pointTargetLayer, int polygonJoinLayer) => fixture.ExecuteAsync($$"""
        INSERT INTO {{_schema}}.features (layer_id, geometry)
        VALUES
            ({{pointTargetLayer}}, ST_SetSRID(ST_MakePoint(5, 5), {{Wgs84}})),
            ({{polygonJoinLayer}}, ST_SetSRID(ST_MakeEnvelope(0, 0, 10, 10), {{Wgs84}}));
        ANALYZE {{_schema}}.features;
        """);

    private async Task<long[]> ReadSpatialJoinCountsAsync(
        NpgsqlConnection connection, int pointTargetLayer, SpatialJoinQuery join)
    {
        var query = CreateQueryBuilder(_schema)
            .BuildSpatialJoinQuery(pointTargetLayer, new FeatureQuery { SpatialReferenceSrid = Wgs84 }, join);
        await using var command = connection.CreateCommand();
        command.CommandText = query.Sql;
        command.Parameters.AddWithValue(pointTargetLayer);
        foreach (var parameter in query.WhereParameters)
        {
            command.Parameters.AddWithValue(parameter);
        }

        return await ReadCountsAsync(command, "matchCount");
    }

    private static SpatialJoinQuery WithinDistance() => Join() with
    {
        JoinLayerSrid = Wgs84,
        Predicate = SpatialJoinPredicate.DWithin,
        DistanceMeters = SearchMeters,
    };

    private async Task<string> ReadPlanAsync(string explain, SpatialJoinQuery join)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = CreateCommand(connection, join, explain);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private async Task<long[]> MatchCountsAsync(SpatialJoinQuery join)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = CreateCommand(connection, join, prefix: string.Empty);
        return await ReadCountsAsync(command, "matchCount");
    }

    private Task<long[]> UnindexedWithinDistanceCountsAsync() => UnindexedCountsAsync(
        JoinLayerId,
        string.Create(CultureInfo.InvariantCulture, $"ST_Distance(t.geometry::geography, j.geometry::geography) <= {SearchMeters}"));

    private Task<long[]> UnindexedIntersectsCountsAsync() => UnindexedCountsAsync(
        ProjectedJoinLayerId,
        $"_ST_Intersects(t.geometry, ST_Transform(j.geometry, {Wgs84}))");

    private async Task<long[]> UnindexedCountsAsync(int joinLayerId, string predicate)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT (SELECT count(*) FROM {_schema}.features j WHERE j.layer_id = {joinLayerId} AND {predicate}) AS matches
            FROM {_schema}.features t WHERE t.layer_id = {TargetLayerId} ORDER BY t.objectid
            """;
        return await ReadCountsAsync(command, "matches");
    }

    private NpgsqlCommand CreateCommand(NpgsqlConnection connection, SpatialJoinQuery join, string prefix)
    {
        var query = CreateQueryBuilder(_schema)
            .BuildSpatialJoinQuery(TargetLayerId, new FeatureQuery { SpatialReferenceSrid = Wgs84 }, join);
        var command = connection.CreateCommand();
        command.CommandText = prefix + query.Sql;
        command.Parameters.AddWithValue(TargetLayerId);
        foreach (var parameter in query.WhereParameters)
        {
            command.Parameters.AddWithValue(parameter);
        }

        return command;
    }

    private static async Task<long[]> ReadCountsAsync(NpgsqlCommand command, string column)
    {
        var counts = new List<long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            counts.Add(reader.GetInt64(reader.GetOrdinal(column)));
        }

        return [.. counts];
    }

    private static IEnumerable<JsonElement> PlanNodes(JsonElement node)
        => node.TryGetProperty("Plans", out var children)
            ? children.EnumerateArray().SelectMany(PlanNodes).Prepend(node)
            : [node];
}
