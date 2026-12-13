// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.TestKit.Attributes;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTest]
    public async Task RasterPoints_ExactViewport_SeparatesOnlyPlainWgs84PointsForProjection()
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
            OutputSrid = 3857,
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
        coordinates.Should().HaveCount(2);
        coordinates[0].X.Should().BeApproximately(-111319.490793, 0.000001);
        coordinates[0].Y.Should().BeApproximately(111325.142866, 0.000001);
        coordinates[1].X.Should().BeApproximately(278298.726983, 0.000001);
        coordinates[1].Y.Should().BeApproximately(278387.075954, 0.000001);
        var measured = new WKBReader().Read(rows.Single()).Coordinate;
        measured.X.Should().BeApproximately(111319.491, 0.001);
        measured.Z.Should().Be(33);
        measured.M.Should().Be(44);
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task RasterPoints_ExplicitTransformation_PreservesPipelineResult()
    {
        var reader = CreateReader("points", Reads.OnePass).Should().BeAssignableTo<IRasterPointBatchReader>().Which;
        var query = Viewport(49, 2) with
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
