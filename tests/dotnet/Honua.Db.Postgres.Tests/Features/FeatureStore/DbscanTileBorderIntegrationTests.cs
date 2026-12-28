// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.SpatialAnalytics.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit;
using Microsoft.Extensions.ObjectPool;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

// An extent too wide for one ground plane is clustered in 400 km tiles measured from its south-west corner.
[Collection("Database")]
public sealed class DbscanTileBorderIntegrationTests(PostgresFixture fixture)
{
    private const double EquatorMetresPerDegree = 111_319.49;
    private const double TileMetres = 400_000;

    [Fact]
    public async Task Cluster_PairAcrossATileBorderFarFromTheMiddleLatitude_StaysTogether()
    {
        var border = TileMetres / EquatorMetresPerDegree;
        var clusters = await ClusterAsync(
            [(1, 0, -70), (2, 40, 70), (3, border - 0.25, 70), (4, border + 0.25, 70)],
            new DbscanCase(EpsMetres: 20_000, MinPoints: 2));

        clusters[3].Should().NotBeNull("the points are 19 km apart").And.Be(clusters[4]);
        clusters[1].Should().BeNull();
        clusters[2].Should().BeNull();
    }

    [Fact]
    public async Task Cluster_TwoClustersSharingOnlyABorderPointNearATileEdge_StayApart()
    {
        var clusters = await ClusterAsync(
            [
                AtEquator(1, 0), AtEquator(2, 4_000),
                AtEquator(11, 377), AtEquator(12, 378), AtEquator(13, 380), AtEquator(14, 386),
                AtEquator(20, 395),
                AtEquator(31, 404), AtEquator(32, 410), AtEquator(33, 412), AtEquator(34, 413)
            ],
            new DbscanCase(EpsMetres: 10_000, MinPoints: 4));

        new[] { 12, 13, 14 }.Should().OnlyContain(id => clusters[id] == clusters[11]);
        new[] { 32, 33, 34 }.Should().OnlyContain(id => clusters[id] == clusters[31]);
        clusters[11].Should().NotBeNull().And.NotBe(clusters[31]);
        clusters[31].Should().NotBeNull();
        new[] { clusters[11], clusters[31] }.Should().Contain(clusters[20]);
    }

    [Fact]
    public async Task Cluster_ChainThroughManyTiles_IsOneCluster()
    {
        var chain = Enumerable.Range(0, 20).Select(step => AtEquator(100 - step, 350 + (90 * step))).ToArray();

        var clusters = await ClusterAsync([AtEquator(1, 0), AtEquator(2, 4_000), .. chain], new DbscanCase(EpsMetres: 100_000, MinPoints: 2));

        chain.Select(point => clusters[point.Id]).Distinct().Should().ContainSingle().Which.Should().NotBeNull();
    }

    [Fact]
    public async Task Cluster_ScatteredPointsAtHighLatitude_MatchesTheDefinitionOfDbscan()
    {
        var dbscan = new DbscanCase(EpsMetres: 40_000, MinPoints: 4);
        var points = ScatteredPoints(dbscan.EpsMetres);
        var neighbours = points.ToDictionary(
            point => point.Id,
            point => points.Where(other => GreatCircleMetres(point, other) <= dbscan.EpsMetres).Select(other => other.Id).ToArray());
        var cores = neighbours.Where(entry => entry.Value.Length >= dbscan.MinPoints).Select(entry => entry.Key).ToHashSet();

        var clusters = await ClusterAsync(points, dbscan);

        cores.Should().HaveCountGreaterThan(100);
        foreach (var core in cores)
        {
            var reached = Reached(core, neighbours, cores);
            clusters[core].Should().NotBeNull();
            cores.Where(other => clusters[other] == clusters[core]).Should().BeEquivalentTo(reached);
        }

        foreach (var (id, around) in neighbours.Where(entry => !cores.Contains(entry.Key)))
        {
            var possible = around.Where(cores.Contains).Select(core => clusters[core]).DefaultIfEmpty(null);
            possible.Should().Contain(clusters[id]);
        }
    }

    [Fact]
    public async Task Cluster_WorldwideExtent_JoinsPointsAcrossTheAntimeridian()
    {
        // The ring leaves no gap wider than eps, so the tiles go all the way round and start at the antimeridian.
        var ring = Enumerable.Range(0, 2_398).Select(step => new MapPoint(100 + step, -179.8 + (0.15 * step), 60));

        var clusters = await ClusterAsync([(1, -179.9, 0), (2, 179.9, 0), (3, 90, 0), .. ring], new DbscanCase(EpsMetres: 100_000, MinPoints: 2));

        clusters[1].Should().NotBeNull("the points are 22 km apart").And.Be(clusters[2]);
        clusters[3].Should().BeNull();
        ring.Select(point => clusters[point.Id]).Distinct().Should().ContainSingle().Which.Should().NotBeNull().And.NotBe(clusters[1]);
    }

    [Fact]
    public async Task Cluster_ManyPointsAroundATileBorder_IsOneCluster()
    {
        var dense = Enumerable.Range(0, 600).Select(step => AtEquator(100 + step, 399 + (step / 300d))).ToArray();

        var clusters = await ClusterAsync([AtEquator(1, 0), AtEquator(2, 4_000), .. dense], new DbscanCase(EpsMetres: 10_000, MinPoints: 5));

        dense.Select(point => clusters[point.Id]).Distinct().Should().ContainSingle().Which.Should().NotBeNull();
        clusters[1].Should().BeNull();
    }

    [Fact]
    public async Task Cluster_PointsNearAPole_AreHeldByFewTiles()
    {
        const int polarPoints = 300;
        var points = Enumerable.Range(0, polarPoints).Select(step => new MapPoint(100 + step, -180 + (1.2 * step), 88.5)).ToList();
        points.Add(new MapPoint(1, 0, -70));

        var plan = await ExplainAsync(points, new DbscanCase(EpsMetres: 100_000, MinPoints: 5));

        var numbered = plan.SkipWhile(line => !line.Contains("CTE numbered", StringComparison.Ordinal)).Skip(1).First();
        var copies = double.Parse(Regex.Match(numbered, "rows=([0-9.]+)").Groups[1].Value, CultureInfo.InvariantCulture);
        copies.Should().BeInRange(polarPoints, 20 * polarPoints);
    }

    [Fact]
    public async Task Cluster_SinglePointLayer_DoesNotOverflowTileColumnRange()
    {
        var clusters = await ClusterAsync(
            [(1, -122.75, 37.5)],
            new DbscanCase(EpsMetres: 100, MinPoints: 1));

        clusters.Should().ContainKey(1);
        clusters[1].Should().NotBeNull();
    }

    [Fact]
    public async Task Cluster_SplitMeridianWithZeroLongitudeSpan_DoesNotOverflowTileColumnRange()
    {
        var clusters = await ClusterAsync(
            [(1, -122.75, 0), (2, -122.75, 0.01), (3, -122.75, 40)],
            new DbscanCase(EpsMetres: 2_000, MinPoints: 2));

        clusters[1].Should().NotBeNull("points 1 and 2 are 1.1 km apart on the same meridian").And.Be(clusters[2]);
        clusters[3].Should().BeNull();
    }

    private static HashSet<long> Reached(long core, Dictionary<long, long[]> neighbours, HashSet<long> cores)
    {
        var reached = new HashSet<long> { core };
        var open = new Queue<long>(reached);
        while (open.TryDequeue(out var id))
        {
            foreach (var next in neighbours[id].Where(next => cores.Contains(next) && reached.Add(next)))
            {
                open.Enqueue(next);
            }
        }

        return reached;
    }

    // No two points are near enough to eps apart for the shape of the Earth model to decide whether they are neighbours.
    private static List<MapPoint> ScatteredPoints(double epsMetres)
    {
        var random = new Random(7);
        var points = new List<MapPoint> { new(1, 0, -70), new(2, 60, -70) };
        while (points.Count < 1_200)
        {
            var candidate = new MapPoint(points.Count + 1, random.NextDouble() * 60, 70 + (random.NextDouble() * 10));
            if (points.TrueForAll(point => Math.Abs((GreatCircleMetres(point, candidate) / epsMetres) - 1) > 0.01))
            {
                points.Add(candidate);
            }
        }

        return points;
    }

    private static double GreatCircleMetres(MapPoint a, MapPoint b)
    {
        const double radius = 6_390_000;
        var (latA, latB) = (double.DegreesToRadians(a.Latitude), double.DegreesToRadians(b.Latitude));
        var latSine = Math.Sin((latB - latA) / 2);
        var lonSine = Math.Sin(double.DegreesToRadians(b.Longitude - a.Longitude) / 2);
        return 2 * radius * Math.Asin(Math.Sqrt((latSine * latSine) + (Math.Cos(latA) * Math.Cos(latB) * lonSine * lonSine)));
    }

    private static MapPoint AtEquator(long id, double kilometres) => new(id, kilometres * 1_000 / EquatorMetresPerDegree, 0);

    private Task<Dictionary<long, long?>> ClusterAsync(IReadOnlyList<MapPoint> points, DbscanCase dbscan)
        => ReadAsync(points, dbscan, async command =>
        {
            var clusters = new Dictionary<long, long?>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                clusters[reader.GetInt64(0)] = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            }

            return clusters;
        });

    private Task<List<string>> ExplainAsync(IReadOnlyList<MapPoint> points, DbscanCase dbscan)
        => ReadAsync(points, dbscan, async command =>
        {
            command.CommandText = "EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF) " + command.CommandText;
            var plan = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                plan.Add(reader.GetString(0));
            }

            return plan;
        });

    private async Task<T> ReadAsync<T>(IReadOnlyList<MapPoint> points, DbscanCase dbscan, Func<NpgsqlCommand, Task<T>> read)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("DbscanTiles");
        try
        {
            var rows = string.Join(',', points.Select(point => FormattableString.Invariant(
                $"({point.Id}, 1, ST_SetSRID(ST_MakePoint({point.Longitude}, {point.Latitude}), 4326), '{{}}')")));
            await fixture.ExecuteAsync($"""
                CREATE TABLE {schema}.features (
                    objectid bigint PRIMARY KEY, layer_id integer, geometry geometry, attributes jsonb);
                INSERT INTO {schema}.features (objectid, layer_id, geometry, attributes) VALUES {rows};
                """);
            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            Configure(command, schema, dbscan);
            return await read(command);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static void Configure(NpgsqlCommand command, string schema, DbscanCase dbscan)
    {
        var pool = new DefaultObjectPoolProvider().Create(new Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy());
        var built = new FeatureQueryBuilder(pool, new GeometryProcessor(), schema).BuildClusterQuery(
            1,
            new FeatureQuery { SpatialReferenceSrid = 4326 },
            new ClusterQuery
            {
                Algorithm = ClusterAlgorithm.DbScan,
                Eps = dbscan.EpsMetres,
                MinPoints = dbscan.MinPoints,
                DistanceUnit = DistanceUnit.Meters,
                ReturnHullPerCluster = false,
                MaxInputFeatures = 10_000
            });
        command.CommandText = built.Sql;
        command.Parameters.AddWithValue(1);
        foreach (var parameter in built.WhereParameters)
        {
            command.Parameters.AddWithValue(parameter);
        }
    }

    private sealed record DbscanCase(double EpsMetres, int MinPoints);

    private readonly record struct MapPoint(long Id, double Longitude, double Latitude)
    {
        public static implicit operator MapPoint((long Id, double Longitude, double Latitude) point)
            => new(point.Id, point.Longitude, point.Latitude);
    }
}
