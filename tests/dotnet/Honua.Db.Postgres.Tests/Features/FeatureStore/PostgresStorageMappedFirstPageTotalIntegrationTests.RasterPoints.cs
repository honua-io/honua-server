// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTest]
    public async Task StreamRasterPointBatchesAsync_MixedGeometry_UsesSourcePageBoundariesAndOrderedProjectedPoints()
    {
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.shapes (id bigint PRIMARY KEY, name text NOT NULL, geom geometry);
            INSERT INTO {{_schema}}.shapes VALUES
                (1, 'excluded', ST_GeomFromText('POINT (5 5)', 4326)),
                (2, 'measured', ST_GeomFromText('POINT ZM (1 1 33 44)', 4326)),
                (3, 'missing', NULL),
                (4, 'line', ST_GeomFromText('LINESTRING (1 0, 2 1, 3 4)', 4326)),
                (5, 'point', ST_GeomFromText('POINT (0 0)', 4326));
            """);
        var reader = CreateReader("shapes", Reads.OnePass).Should().BeAssignableTo<IRasterPointBatchReader>().Which;
        var query = new FeatureQuery
        {
            OutputSrid = 3857,
            ExcludeAttributes = true,
            IncludeZ = true,
            IncludeM = true,
            Offset = 0,
            OrderBy = [OrderByClause.Asc("id")],
            EnforcedSqlFilter = new SqlFragment("\"id\" > @p0", [1L])
        };
        var rows = new List<byte[]>();
        var batch = new RasterPointBatch(3, bytes => rows.Add(bytes.ToArray()),
            (_, _) => throw new InvalidOperationException("Unbounded queries must retain the geometry fallback."));
        await using var stream = reader.StreamRasterPointBatchesAsync(query, batch).GetAsyncEnumerator();
        (await stream.MoveNextAsync()).Should().BeTrue();
        stream.Current.Should().Be(3);
        var point = new WKBReader().Read(rows.Single()).Coordinate;
        point.X.Should().BeApproximately(111319.491, 0.001);
        point.Z.Should().Be(33);
        point.M.Should().Be(44);

        rows.Clear();
        (await stream.MoveNextAsync()).Should().BeTrue();
        stream.Current.Should().Be(1);
        new WKBReader().Read(rows.Single()).Coordinate.X.Should().Be(0);
        await AssertSessionRestoredAsync();
        (await stream.MoveNextAsync()).Should().BeFalse();
    }
}
