// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTest]
    public async Task RasterPoints_MercatorViewport_ProjectsOnlyVerifiedWgs84Points()
    {
        await CreateProjectionShapesAsync();
        await fixture.ExecuteAsync($$"""
            INSERT INTO {{_schema}}.shapes VALUES
                (6, 'southern', ST_GeomFromText('POINT (-157.5 -75)', 4326)),
                (7, 'equator', ST_GeomFromText('POINT (0 0)', 4326)),
                (8, 'past edge', ST_GeomFromText('POINT (0 85.051129)', 4326)),
                (9, 'filtered', ST_GeomFromText('POINT (1 2)', 4326));
            """);
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = MercatorViewport() with
        {
            IncludeZ = true,
            IncludeM = true,
            EnforcedSqlFilter = new SqlFragment("\"id\" <> @p0", [9L])
        };
        await using var baseline = reader.StreamRasterGeometryBatchesAsync(query, 10).GetAsyncEnumerator();
        (await baseline.MoveNextAsync()).Should().BeTrue();
        var page = baseline.Current;
        page.Select(row => row.Id).Should().Equal(1L, 2L, 3L, 4L, 5L, 6L, 7L);
        (await baseline.MoveNextAsync()).Should().BeFalse();

        var rows = new List<byte[]>();
        var coordinates = new List<(double X, double Y)>();
        var batch = new RasterPointBatch(3, bytes => rows.Add(bytes.ToArray()), (x, y) => coordinates.Add((x, y)));
        var counts = new List<int>();
        await foreach (var count in reader.StreamRasterPointBatchesAsync(query, batch))
        {
            counts.Add(count);
        }

        counts.Should().Equal(3, 3, 1);
        rows.Single().Should().Equal(page[1].Geometry!);
        var wkb = new WKBReader();
        coordinates.Should().Equal(new[] { page[0], page[5], page[6] }
            .Select(row => wkb.Read(row.Geometry!).Coordinate).Select(point => (point.X, point.Y)));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task RasterPoints_PartialMercatorTile_MatchesPostGisAtAndAcrossEdges()
    {
        // Tile 2/2/1 has exact west and south edges at zero. Straddle the other
        // two edges by about a nanodegree to avoid relying on a PROJ round trip.
        const double edge = SpatialConstants.WebMercatorExtent / 2;
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.shapes (id bigint PRIMARY KEY, name text NOT NULL, geom geometry(Point, 4326));
            INSERT INTO {{_schema}}.shapes VALUES
                (8, 'north outside', ST_GeomFromText('POINT (30 66.513260444)', 4326)),
                (7, 'north inside', ST_GeomFromText('POINT (30 66.513260442)', 4326)),
                (6, 'east outside', ST_GeomFromText('POINT (90.000000001 40)', 4326)),
                (5, 'east inside', ST_GeomFromText('POINT (89.999999999 40)', 4326)),
                (4, 'south outside', ST_GeomFromText('POINT (60 -0.000000001)', 4326)),
                (3, 'south edge', ST_GeomFromText('POINT (60 0)', 4326)),
                (2, 'west outside', ST_GeomFromText('POINT (-0.000000001 40)', 4326)),
                (1, 'west edge', ST_GeomFromText('POINT (0 40)', 4326));
            """);
        var expected = await ReadProjectedTilePointsAsync(edge);
        expected.Select(point => point.Id).Should().Equal(1L, 3L, 5L, 7L);
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = MercatorViewport(new Envelope(0, edge, 0, edge));
        var coordinates = new List<(double X, double Y)>();
        var batch = new RasterPointBatch(3,
            _ => throw new InvalidOperationException("Ordinary WGS84 points should use the native point path."),
            (x, y) => coordinates.Add((x, y)));
        var counts = new List<int>();
        await foreach (var count in reader.StreamRasterPointBatchesAsync(query, batch))
        {
            counts.Add(count);
        }

        counts.Should().Equal(3, 1);
        coordinates.Should().HaveCount(expected.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            coordinates[i].X.Should().BeApproximately(expected[i].X, 0.000001);
            coordinates[i].Y.Should().BeApproximately(expected[i].Y, 0.000001);
        }
        await AssertSessionRestoredAsync();
    }

    [IntegrationTheory]
    [InlineData("auto", 8, 0)]
    [InlineData("force_generic_plan", 0, 8)]
    public async Task RasterPoints_FilteredNativeBounds_ReplansOnlyInAutoModeAndPreservesPolicy(
        string mode, int custom, int generic)
    {
        if (mode != "auto")
        {
            await using var setup = await _source.OpenConnectionAsync();
            await using var force = new NpgsqlCommand("SET plan_cache_mode = force_generic_plan", setup);
            await force.ExecuteNonQueryAsync();
        }

        var reader = CreateReader("points", Reads.OnePass);
        for (var i = 0; i < 8; i++)
        {
            var query = Viewport(i % 2 == 0 ? 49 : 2, 4) with
            {
                ExcludeAttributes = true,
                Limit = null,
                SqlFilter = new SqlFragment("\"name\" = @p0", [i % 3 == 0 ? "point 1" : "point 50"]),
                EnforcedSqlFilter = new SqlFragment("\"id\" > @p0", [1L])
            };
            var points = new List<(double X, double Y)>();
            var batch = new RasterPointBatch(8, _ => throw new InvalidOperationException(), (x, y) => points.Add((x, y)));
            await foreach (var count in reader.StreamRasterPointBatchesAsync(query, batch))
            {
                count.Should().Be(1);
            }

            points.Should().Equal(i % 2 == 0 && i % 3 != 0 ? [(49d, 0d)] : Array.Empty<(double, double)>());
        }

        await AssertPointMapPlansAsync("filtered-point-map", (mode, custom, generic));
    }

    [IntegrationTheory]
    [InlineData("1", "0")]
    [InlineData("16", "16")]
    public async Task RasterPoints_FilteredNativeBounds_SkipsOnlySinglePagePrefetchAndRestoresIt(string session, string scoped)
    {
        await using (var setup = await _source.OpenConnectionAsync())
        {
            await using var set = new NpgsqlCommand($"SET effective_io_concurrency = {session}", setup);
            await set.ExecuteNonQueryAsync();
        }

        var query = Viewport(49, 4) with
        {
            ExcludeAttributes = true,
            Limit = null,
            SqlFilter = new SqlFragment(
                "\"name\" = @p0 AND pg_catalog.current_setting('effective_io_concurrency') = @p1", ["point 50", scoped])
        };
        var points = new List<(double X, double Y)>();
        var batch = new RasterPointBatch(8, _ => throw new InvalidOperationException(), (x, y) => points.Add((x, y)));
        await foreach (var count in CreateReader("points", Reads.OnePass).StreamRasterPointBatchesAsync(query, batch))
        {
            count.Should().Be(1);
        }

        points.Should().Equal((49d, 0d));
        await using var connection = await _source.OpenConnectionAsync();
        await using var show = new NpgsqlCommand("SHOW effective_io_concurrency", connection);
        (await show.ExecuteScalarAsync()).Should().Be(session);
    }

    private async Task AssertPointMapPlansAsync(string tag, (string Mode, int Custom, int Generic) expected)
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT current_setting('plan_cache_mode'), coalesce(sum(custom_plans), 0)::int, coalesce(sum(generic_plans), 0)::int
            FROM pg_prepared_statements WHERE statement LIKE @prefix
            """, connection);
        command.Parameters.AddWithValue("prefix", $"SELECT ALL /* honua:{tag} */%");
        await using var plans = await command.ExecuteReaderAsync();
        (await plans.ReadAsync()).Should().BeTrue();
        plans.GetString(0).Should().Be(expected.Mode);
        plans.GetInt32(1).Should().Be(expected.Custom);
        plans.GetInt32(2).Should().Be(expected.Generic);
    }

    [IntegrationTest]
    public async Task RasterPoints_AlternatingMercatorZooms_UsesTileBoundsAndRestoresPlannerSettings()
    {
        var reader = CreateReader("points", Reads.OnePass);
        var world = MercatorViewport();
        var small = MercatorViewport(new Envelope(-1, 1, -1, 1));
        for (var i = 0; i < 8; i++)
        {
            var query = i % 2 == 0 ? small : world;
            var points = new List<(double X, double Y)>();
            var batch = new RasterPointBatch(64,
                _ => throw new InvalidOperationException("Expected two-dimensional WGS84 points."),
                (x, y) => points.Add((x, y)));
            var total = 0;
            await foreach (var count in reader.StreamRasterPointBatchesAsync(query, batch))
            {
                total += count;
            }

            total.Should().Be(i % 2 == 0 ? 1 : 250);
            points.Should().HaveCount(total);
            points[0].Should().Be((0d, 0d));
        }

        await AssertSessionRestoredAsync();
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("""
            SELECT current_setting('plan_cache_mode'), sum(custom_plans)::int, sum(generic_plans)::int
            FROM pg_prepared_statements WHERE statement LIKE 'SELECT ALL /* honua:projected-grid-points */%'
            """, connection);
        await using var plans = await command.ExecuteReaderAsync();
        (await plans.ReadAsync()).Should().BeTrue();
        plans.GetString(0).Should().Be("auto");
        plans.GetInt32(1).Should().Be(8);
        plans.GetInt32(2).Should().Be(0);
    }

    private async Task<List<(long Id, double X, double Y)>> ReadProjectedTilePointsAsync(double edge)
    {
        // Independently intersect projected points in metres. The reader transforms
        // the tile into WGS84 and tests the source coordinates instead.
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $$"""
            SELECT id, ST_X(point), ST_Y(point)
            FROM (SELECT id, ST_Transform(geom, 3857) AS point FROM {{_schema}}.shapes) AS projected
            WHERE ST_Intersects(point, ST_MakeEnvelope(0, 0, $1, $1, 3857))
            ORDER BY id
            """;
        command.Parameters.AddWithValue(edge);
        await using var rows = await command.ExecuteReaderAsync();
        var points = new List<(long Id, double X, double Y)>();
        while (await rows.ReadAsync())
        {
            points.Add((rows.GetInt64(0), rows.GetDouble(1), rows.GetDouble(2)));
        }
        return points;
    }

    private static FeatureQuery MercatorViewport(Envelope? box = null)
    {
        const double edge = SpatialConstants.WebMercatorExtent;
        box ??= new Envelope(-edge, edge, -edge, edge);
        return new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                new GeometryFactory(new PrecisionModel(), 3857).ToGeometry(box).AsBinary(),
                SpatialRelationship.Intersects, 3857, isSimpleEnvelope: true, allowEnvelopeOnly: true,
                envelopeMinX: box.MinX, envelopeMinY: box.MinY, envelopeMaxX: box.MaxX, envelopeMaxY: box.MaxY),
            OutputSrid = 3857,
            ExcludeAttributes = true,
            Limit = null,
            Offset = 0
        };
    }

    [IntegrationTest]
    public async Task RasterPoints_StreamingViewport_RechecksNativeCoordinatesBeforeBatching()
    {
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.shapes (id bigint PRIMARY KEY, name text NOT NULL, geom geometry);
            INSERT INTO {{_schema}}.shapes VALUES
                (7, 'outside Y', ST_GeomFromText('POINT (1 2.5000000001)', 4326)),
                (6, 'edge', ST_GeomFromText('POINT (2.5 2.5)', 4326)),
                (5, 'overlapping box only', ST_GeomFromText('LINESTRING (-1 2.1, 0 3.1)', 4326)),
                (4, 'crosses', ST_GeomFromText('LINESTRING (-3 1, 4 1)', 4326)),
                (3, 'filtered', ST_GeomFromText('POINT (0 0)', 4326)),
                (2, 'outside', ST_GeomFromText('POINT (2.5000000001 1)', 4326)),
                (1, 'edge', ST_GeomFromText('POINT (-0.5 -0.5)', 4326));
            """);
        var reader = CreateReader("shapes", Reads.OnePass).Should().BeAssignableTo<IRasterPointBatchReader>().Which;
        var query = Viewport(2, 2) with
        {
            Limit = null,
            Offset = 0,
            EnforcedSqlFilter = new SqlFragment("\"id\" <> @p0", [3L]),
            ExcludeAttributes = true
        };
        var rows = new List<(double X, double Y)?>();
        var batch = new RasterPointBatch(2, bytes =>
        {
            new WKBReader().Read(bytes.ToArray()).GeometryType.Should().Be("LineString");
            rows.Add(null);
        }, (x, y) => rows.Add((x, y)));
        var counts = new List<int>();
        await foreach (var count in reader.StreamRasterPointBatchesAsync(query, batch))
        {
            counts.Add(count);
        }

        counts.Should().Equal(2, 1);
        rows.Should().Equal((-0.5, -0.5), null, (2.5, 2.5));
        (await PreparedStatementsAsync()).Should().Contain(sql => sql.Contains(")[0] BETWEEN", StringComparison.Ordinal));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTheory]
    [InlineData(4326, 100)]
    [InlineData(3857, 100)]
    [InlineData(4326, null)]
    [InlineData(3857, null)]
    public async Task RasterPoints_ExactViewport_SeparatesOnlyPlainWgs84Points(int srid, int? limit)
    {
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.mixed_coordinates (id bigint PRIMARY KEY, name text NOT NULL, geom geometry);
            INSERT INTO {{_schema}}.mixed_coordinates VALUES
                (1, 'point', ST_GeomFromText('POINT (-1 1)', 4326)),
                (2, 'measured', ST_GeomFromText('POINT ZM (1 -1 33 44)', 4326)),
                (3, 'edge', ST_GeomFromText('POINT (2.5 2.5)', 4326)),
                (4, 'outside', ST_GeomFromText('POINT (2.5000000001 1)', 4326));
            """);
        var reader = CreateReader("mixed_coordinates", Reads.OnePass).Should().BeAssignableTo<IRasterPointBatchReader>().Which;
        var viewport = Viewport(2, 2);
        var query = viewport with
        {
            SpatialFilter = viewport.SpatialFilter!.Value with { EnvelopeMinX = -1, EnvelopeMinY = -1 },
            Limit = limit,
            OutputSrid = srid,
            ExcludeAttributes = true,
            IncludeZ = true,
            IncludeM = true
        };
        var rows = new List<byte[]>();
        var coordinates = new List<(double X, double Y)>();
        var batch = new RasterPointBatch(4, bytes => rows.Add(bytes.ToArray()), (x, y) => coordinates.Add((x, y)));
        await foreach (var count in reader.StreamRasterPointBatchesAsync(query, batch))
        {
            count.Should().Be(3);
        }
        AssertViewportCoordinates(srid, coordinates);
        var measured = new WKBReader().Read(rows.Single()).Coordinate;
        measured.X.Should().BeApproximately(srid == 4326 ? 1 : 111319.490793, 0.001);
        measured.Z.Should().Be(33);
        measured.M.Should().Be(44);
        await AssertSessionRestoredAsync();
    }

    private static void AssertViewportCoordinates(int srid, List<(double X, double Y)> coordinates)
    {
        if (srid == 4326)
        {
            coordinates.Should().Equal((-1d, 1d), (2.5d, 2.5d));
            return;
        }

        coordinates.Should().HaveCount(2);
        coordinates[0].X.Should().BeApproximately(-111319.490793, 0.000001);
        coordinates[0].Y.Should().BeApproximately(111325.142866, 0.000001);
        coordinates[1].X.Should().BeApproximately(278298.726983, 0.000001);
        coordinates[1].Y.Should().BeApproximately(278387.075954, 0.000001);
    }

    [IntegrationTheory]
    [InlineData(4326)]
    [InlineData(3857)]
    public async Task RasterPoints_ExplicitTransformation_PreservesPipelineResult(int filterSrid)
    {
        var reader = CreateReader("points", Reads.OnePass).Should().BeAssignableTo<IRasterPointBatchReader>().Which;
        var viewport = filterSrid == 3857 ? MercatorViewport() : Viewport(49, 2);
        var query = viewport with
        {
            OutputSrid = 3857,
            ExcludeAttributes = true,
            ObjectIds = [52L],
            OutputDatumTransformation = new DatumTransformationSelection
            {
                Name = "noop",
                FromSrid = 4326,
                ToSrid = 3857,
                ProjPipeline = "+proj=noop"
            }
        };
        var rows = new List<byte[]>();
        var batch = new RasterPointBatch(4, bytes => rows.Add(bytes.ToArray()),
            (_, _) => throw new InvalidOperationException("Explicit transformations must use PostGIS."));
        await foreach (var count in reader.StreamRasterPointBatchesAsync(query, batch))
        {
            count.Should().Be(1);
        }
        var point = new WKBReader().Read(rows.Single()).Coordinate;
        point.X.Should().Be(1);
        point.Y.Should().Be(1);
    }
}
