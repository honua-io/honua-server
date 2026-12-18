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

    private static FeatureQuery MercatorViewport()
    {
        const double edge = SpatialConstants.WebMercatorExtent;
        var box = new Envelope(-edge, edge, -edge, edge);
        return new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                new GeometryFactory(new PrecisionModel(), 3857).ToGeometry(box).AsBinary(),
                SpatialRelationship.Intersects, 3857, isSimpleEnvelope: true, allowEnvelopeOnly: true,
                envelopeMinX: -edge, envelopeMinY: -edge, envelopeMaxX: edge, envelopeMaxY: edge),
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
