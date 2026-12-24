// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTheory]
    [InlineData(4326, null)]
    [InlineData(3857, null)]
    [InlineData(4326, 3)]
    public async Task RasterPoints_OrderedRows_SendOnlyMissingKeyIndicatorAndRejectNullKeys(int srid, int? limit)
    {
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.shapes (id bigint, name text NOT NULL, geom geometry(Point, 4326));
            INSERT INTO {{_schema}}.shapes VALUES
                (NULL, 'hidden', ST_GeomFromText('POINT (0 1)', 4326)),
                (9223372036854775807, 'last', ST_GeomFromText('POINT (2 1)', 4326)),
                (-9223372036854775808, 'first', ST_GeomFromText('POINT (1 1)', 4326));
            """);
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = srid == 3857 ? MercatorViewport() : Viewport(2, 1) with { Limit = limit, ExcludeAttributes = true };
        var secured = query with { EnforcedSqlFilter = new SqlFragment("\"name\" <> @p0", ["hidden"]) };
        var points = new List<double>();
        var batch = new RasterPointBatch(1, _ => throw new InvalidOperationException(), (x, _) => points.Add(x));

        (await reader.StreamRasterPointBatchesAsync(secured, batch).ToArrayAsync()).Should().Equal(1, 1);
        points.Should().HaveCount(2).And.BeInAscendingOrder();
        var statements = await PreparedStatementsAsync();
        statements.Should().Contain(sql => sql.Contains("::bigint IS NULL THEN TRUE END AS missing_key", StringComparison.Ordinal),
            "the renderer requires ordered rows but does not use their identifiers");

        points.Clear();
        Func<Task> read = async () => await reader.StreamRasterPointBatchesAsync(query, batch).ToArrayAsync();
        await read.Should().ThrowAsync<SourceSchemaDriftException>();
        points.Should().HaveCount(2, "the missing key must be rejected before its point reaches the renderer");
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task RasterPoints_SymbolMargin_PreservesOrderedInteriorPagesAndPolicy()
    {
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.shapes (id bigint PRIMARY KEY, name text NOT NULL, geom geometry);
            INSERT INTO {{_schema}}.shapes VALUES
                (1, 'west boundary', ST_GeomFromText('POINT (-0.5 1)', 4326)),
                (2, 'west exterior', ST_GeomFromText('POINT (-0.65 1)', 4326)),
                (3, 'excluded by policy', ST_GeomFromText('POINT (2.6 1)', 4326)),
                (4, 'crosses', ST_GeomFromText('LINESTRING (-3 1, 4 1)', 4326)),
                (5, 'outside line', ST_GeomFromText('LINESTRING (2.55 1, 2.6 2)', 4326)),
                (6, 'past padding', ST_GeomFromText('POINT (2.7500000001 1)', 4326)),
                (7, 'north exterior', ST_GeomFromText('POINT (1 2.6)', 4326)),
                (8, 'east boundary', ST_GeomFromText('POINT (2.5 2.5)', 4326)),
                (9, 'other CRS outside viewport', ST_GeomFromText('POINT (2.6 1)', 3857));
            """);
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = Viewport(2, 2) with
        {
            Limit = null,
            Offset = 0,
            OutputSrid = 4326,
            EnforcedSqlFilter = new SqlFragment("\"id\" <> @p0", [3L]),
            ExcludeAttributes = true
        };
        var rows = new List<(double X, double Y)?>();
        var edge = new List<(double X, double Y)>();
        var batch = new RasterPointBatch(2, _ => rows.Add(null), (x, y) => rows.Add((x, y)))
        {
            Margin = new RasterPointMargin(0.25, 0.125, (x, y) => edge.Add((x, y)))
        };
        var counts = await reader.StreamRasterPointBatchesAsync(query, batch).ToArrayAsync();

        counts.Should().Equal(2, 1);
        rows.Should().Equal((-0.5, 1.0), null, (2.5, 2.5));
        edge.Should().Equal((-0.65, 1.0), (1.0, 2.6));
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task RasterPoints_Wgs84Margin_ProjectsOnlyPermittedExteriorSymbolsWithoutCountingThem()
    {
        var reader = CreateReader("points", Reads.OnePass);
        var query = Viewport(1, 0) with
        {
            Limit = null,
            Offset = 0,
            SpatialReferenceSrid = 4326,
            OutputSrid = 3857,
            OrderBy = [OrderByClause.Asc("id")],
            EnforcedSqlFilter = new SqlFragment("\"id\" <> @p0", [51L]),
            ExcludeAttributes = true
        };
        // Extend the reference viewport north so PostGIS projects (1, 1). Policy hides (0, 1).
        var reference = query with { SpatialFilter = Viewport(1, 1).SpatialFilter };
        var page = (await reader.StreamRasterGeometryBatchesAsync(reference, 4).ToArrayAsync()).Single();
        page.Select(row => row.Id).Should().Equal(1L, 2L, 52L);
        var projected = new WKBReader().Read(page[2].Geometry!).Coordinate;
        var interior = new List<(double X, double Y)>();
        var exterior = new List<(double X, double Y)>();
        var batch = new RasterPointBatch(1, _ => throw new InvalidOperationException(), (x, y) => interior.Add((x, y)))
        {
            Margin = new RasterPointMargin(0.25, 0.625, (x, y) => exterior.Add((x, y)))
        };

        var counts = await reader.StreamRasterPointBatchesAsync(query, batch).ToArrayAsync();

        counts.Should().Equal(1, 1);
        interior.Should().HaveCount(2);
        interior[0].Should().Be((0d, 0d));
        interior[1].X.Should().BeApproximately(projected.X, 0.000001);
        interior[1].Y.Should().Be(0);
        exterior.Should().ContainSingle();
        exterior[0].X.Should().BeApproximately(projected.X, 0.000001);
        exterior[0].Y.Should().BeApproximately(projected.Y, 0.000001);
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task RasterPoints_Wgs84Margin_ClipsNorthernPaddingWithoutDroppingSouthernSymbols()
    {
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.shapes (id bigint PRIMARY KEY, name text NOT NULL, geom geometry);
            INSERT INTO {{_schema}}.shapes VALUES
                (1, 'interior', ST_GeomFromText('POINT (0 0)', 4326)),
                (2, 'south exterior', ST_GeomFromText('POINT (0 -1)', 4326)),
                (3, 'beyond Mercator', ST_GeomFromText('POINT (0 86)', 4326));
            """);
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = Viewport(1, 84) with
        {
            Limit = null,
            SpatialReferenceSrid = 4326,
            OutputSrid = 3857,
            OrderBy = [OrderByClause.Asc("id")],
            ExcludeAttributes = true
        };
        var exterior = new List<double>();
        var batch = new RasterPointBatch(4, _ => throw new InvalidOperationException(), (_, _) => { })
        {
            Margin = new RasterPointMargin(0.25, 3.5, (_, y) => exterior.Add(y))
        };

        var counts = await reader.StreamRasterPointBatchesAsync(query, batch).ToArrayAsync();

        counts.Should().Equal(1);
        exterior.Should().ContainSingle().Which.Should().BeNegative();
    }

    [IntegrationTheory]
    [InlineData(4326, -1)]
    [InlineData(4326, 1)]
    [InlineData(3857, -1)]
    [InlineData(3857, 1)]
    public async Task RasterPoints_AntimeridianMargin_WrapsOnlyPermittedFarSideSymbols(int outputSrid, int edgeSign)
    {
        var viewport = new Envelope(edgeSign * 179, edgeSign * 179.96875, -0.5, 0.5);
        var (counts, interior, exterior) = await ReadAntimeridianPointsAsync(viewport, outputSrid);

        var scale = edgeSign * (outputSrid == 4326 ? 1d : SpatialConstants.WebMercatorExtent / 180d);
        counts.Should().Equal(2, 1);
        interior.Should().HaveCount(3);
        interior[0].Should().BeApproximately(179.875 * scale, 0.000001);
        interior[1].Should().BeApproximately(179.5 * scale, 0.000001);
        interior[2].Should().BeApproximately(179.25 * scale, 0.000001);
        exterior.Should().HaveCount(2);
        exterior[0].Should().BeApproximately((360 - 179.875) * scale, 0.000001);
        exterior[1].Should().BeApproximately(178.875 * scale, 0.000001);
    }

    [IntegrationTheory]
    [InlineData(4326, -1, 179.5625)]
    [InlineData(4326, 1, 179.5625)]
    [InlineData(3857, -1, 179.6875)]
    [InlineData(3857, 1, 179.6875)]
    public async Task RasterPoints_AsymmetricWorldMargins_UseNearestEdgeOnce(
        int outputSrid, int edgeSign, double opposite)
    {
        var viewport = new Envelope(edgeSign * 179.96875, -edgeSign * opposite, -0.5, 0.5);
        var (counts, interior, exterior) = await ReadAntimeridianPointsAsync(viewport, outputSrid);

        counts.Should().Equal(2, 2, 2, 1);
        interior.Should().HaveCount(7).And.OnlyHaveUniqueItems();
        var scale = edgeSign * (outputSrid == 4326 ? 1d : SpatialConstants.WebMercatorExtent / 180d);
        exterior.Should().ContainSingle().Which.Should().BeApproximately(180.125 * scale, 0.000001);
    }

    [IntegrationTheory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task RasterPoints_FullMercatorHeight_KeepsHorizontalMargin(int edgeSign)
    {
        const double latitude = SpatialConstants.WebMercatorMaxLatitude;
        var viewport = new Envelope(edgeSign * 179, edgeSign * 180, -latitude, latitude);
        var (counts, interior, exterior) = await ReadAntimeridianPointsAsync(viewport, 3857, height: 0);

        counts.Should().Equal(2, 1);
        interior.Should().HaveCount(3);
        exterior.Should().HaveCount(2);
        (edgeSign * exterior[0]).Should().BeGreaterThan(SpatialConstants.WebMercatorExtent);
    }

    [IntegrationTheory]
    [InlineData(4326, 180d)]
    [InlineData(3857, 179.96875)]
    public async Task RasterPoints_OverlappingAntimeridianMargins_DrawsInteriorPointsOnlyOnce(int outputSrid, double edge)
    {
        var viewport = new Envelope(-edge, edge, -0.5, 0.5);
        var (counts, interior, exterior) = await ReadAntimeridianPointsAsync(viewport, outputSrid);

        counts.Should().Equal(2, 2, 2, 2);
        interior.Should().HaveCount(8).And.OnlyHaveUniqueItems();
        exterior.Should().BeEmpty();
    }

    private async Task<(int[] Counts, List<double> Interior, List<double> Exterior)> ReadAntimeridianPointsAsync(
        Envelope box, int outputSrid, double height = 0.125)
    {
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.shapes (id bigint PRIMARY KEY, name text NOT NULL, geom geometry(Point, 4326));
            INSERT INTO {{_schema}}.shapes
            SELECT id, name, ST_SetSRID(ST_MakePoint(lon, 0), 4326) FROM (VALUES
                (1, 'near seam', 179.875), (2, 'near seam', -179.875),
                (3, 'ordinary margin', 178.875), (4, 'ordinary margin', -178.875),
                (5, 'past opposite padding', 179.5), (6, 'past opposite padding', -179.5),
                (7, 'interior', 179.25), (8, 'interior', -179.25),
                (9, 'outside world', 180.0625), (10, 'outside world', -180.0625),
                (11, 'denied', 179.9375), (12, 'denied', -179.9375)
            ) AS points(id, name, lon);
            """);
        var query = new FeatureQuery
        {
            SpatialFilter = SpatialFilter.Create(
                new GeometryFactory(new PrecisionModel(), 4326).ToGeometry(box).AsBinary(),
                SpatialRelationship.Intersects, 4326, isSimpleEnvelope: true, allowEnvelopeOnly: true,
                envelopeMinX: box.MinX, envelopeMinY: box.MinY, envelopeMaxX: box.MaxX, envelopeMaxY: box.MaxY),
            SpatialReferenceSrid = 4326,
            OutputSrid = outputSrid,
            OrderBy = [OrderByClause.Asc("id")],
            EnforcedSqlFilter = new SqlFragment("\"name\" <> @p0", ["denied"]),
            ExcludeAttributes = true
        };
        var interior = new List<double>();
        var exterior = new List<double>();
        var batch = new RasterPointBatch(2, _ => throw new InvalidOperationException(), (x, _) => interior.Add(x))
        {
            Margin = new RasterPointMargin(0.25, height, (x, _) => exterior.Add(x))
        };
        var reader = CreateReader("shapes", Reads.OnePass);
        var counts = await reader.StreamRasterPointBatchesAsync(query, batch).ToArrayAsync();
        await AssertSessionRestoredAsync();
        return (counts, interior, exterior);
    }

    [IntegrationTest]
    public async Task RasterPoints_SymbolMargin_ExplicitLimitKeepsOriginalPage()
    {
        var reader = CreateReader("points", Reads.OnePass);
        var query = Viewport(0, 0) with { Limit = 4, OutputSrid = 4326, ExcludeAttributes = true };
        var margin = new RasterPointMargin(1, 1,
            (_, _) => throw new InvalidOperationException("A limited page cannot include exterior symbols."));
        var batch = new RasterPointBatch(4, _ => { }, (_, _) => { }) { Margin = margin };

        var counts = await reader.StreamRasterPointBatchesAsync(query, batch).ToArrayAsync();

        counts.Should().Equal(1);
        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task RasterPoints_SymbolMargin_CancellationStopsExteriorOnlyStream()
    {
        var reader = CreateReader("points", Reads.OnePass);
        var query = Viewport(0, 0) with
        {
            Limit = null,
            OutputSrid = 4326,
            EnforcedSqlFilter = new SqlFragment("\"id\" > @p0", [1L]),
            ExcludeAttributes = true
        };
        using var cancellation = new CancellationTokenSource();
        var seen = 0;
        var batch = new RasterPointBatch(2, _ => { }, (_, _) => { })
        {
            Margin = new RasterPointMargin(1, 1, (_, _) =>
            {
                seen++;
                cancellation.Cancel();
            })
        };
        Func<Task> read = async () => await reader.StreamRasterPointBatchesAsync(query, batch, cancellation.Token)
            .ToArrayAsync(cancellation.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
        seen.Should().Be(1);
        await AssertSessionRestoredAsync();
    }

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
