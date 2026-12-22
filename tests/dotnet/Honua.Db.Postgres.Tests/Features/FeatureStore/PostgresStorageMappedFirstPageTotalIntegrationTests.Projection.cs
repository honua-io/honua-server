// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.TestKit.Attributes;
using Honua.TestKit.Formats;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFirstPageTotalIntegrationTests
{
    [IntegrationTheory]
    [InlineData(100)]
    [InlineData(0)]
    public async Task GetMvtTileAsync_MercatorProjection_ValidatesSourceOnce(int limit)
    {
        await CreateProjectionShapesAsync();
        var reader = CreateReader("shapes", Reads.OnePass);
        var payload = await reader.GetMvtTileAsync(1, 0, 0, 0,
            new FeatureQuery { OutputSrid = 3857 },
            new TileOptions { TileBuffer = 0, TileExtent = 4096 },
            new TileLimits { MaxFeaturesPerTile = limit });

        payload.Should().NotBeNull();
        var sql = (await PreparedStatementsAsync()).Single(statement => statement.Contains("ST_AsMVT(", StringComparison.Ordinal));
        MvtTileDecoder.Decode(payload!).Layer("layer").Features
            .Select(feature => Convert.ToInt64(feature.Attributes["objectid"], System.Globalization.CultureInfo.InvariantCulture))
            .Should().BeEquivalentTo(new long[] { 1, 2, 4, 5 });
        sql.Should().Contain("ST_3DPerimeter(", Exactly.Once(),
            "the source filter already excludes non-finite coordinates before projecting the tile");
    }

    [IntegrationTheory]
    [InlineData(MetadataV2GeometryType.LineString)]
    [InlineData(MetadataV2GeometryType.MultiPolygon)]
    public async Task QueryAsync_NonPointPage_ReusesBoundsWithoutLosingMixedOrInvalidRows(MetadataV2GeometryType type)
    {
        _geometryType = type;
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.mixed (id bigint PRIMARY KEY, name text NOT NULL, geom geometry);
            INSERT INTO {{_schema}}.mixed VALUES
                (1, 'line', ST_GeomFromText('LINESTRING Z (0 1 2, 3 4 5)', 4326)),
                (2, 'polygon', ST_GeomFromText('MULTIPOLYGON (((0 0, 0 2, 2 2, 0 0)))', 4326)),
                (3, 'empty', ST_GeomFromText('LINESTRING EMPTY', 4326)),
                (4, 'measured', ST_GeomFromText('POINT ZM (1 2 3 4)', 4326)),
                (5, 'late nan', ST_GeomFromText('LINESTRING (1 1, 2 NaN, 3 3)', 4326)),
                (6, 'infinite', ST_SetSRID(ST_MakeLine(ST_Point(0, 1), ST_Point(0, 'Infinity'::float8)), 4326)),
                (7, 'missing', NULL);
            """);

        var reader = CreateReader("mixed", Reads.OnePass);
        var page = await reader.QueryAsync(1, new FeatureQuery { Limit = 100, IncludeZ = true, IncludeM = true });

        page.TotalCount.Should().Be(7);
        page.Items.Select(item => item.Id).Should().Equal(1L, 2L, 3L, 4L, 5L, 6L, 7L);
        var wkb = new WKBReader();
        wkb.Read(page.Items[0].Geometry!).Coordinates[1].Z.Should().Be(5);
        wkb.Read(page.Items[1].Geometry!).Area.Should().Be(2);
        wkb.Read(page.Items[2].Geometry!).IsEmpty.Should().BeTrue();
        wkb.Read(page.Items[3].Geometry!).Coordinate.M.Should().Be(4);
        page.Items.Skip(4).Should().OnlyContain(item => item.Geometry == null);
        var sql = (await PreparedStatementsAsync()).Single(statement => statement.Contains("ST_AsEWKB(", StringComparison.Ordinal));
        sql.Split("::box3d", StringSplitOptions.None).Should().HaveCount(2, "all six extrema use one box per geometry");
    }

    [IntegrationTest]
    public async Task GetExtentAsync_MeasuredLines_UsesSpatialCoordinatesOnly()
    {
        _geometryType = MetadataV2GeometryType.LineString;
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.measures (id bigint PRIMARY KEY, name text NOT NULL, geom geometry);
            INSERT INTO {{_schema}}.measures VALUES
                (1, 'measured', ST_SetSRID(ST_MakeLine(ARRAY[
                    ST_MakePointM(1, 1, 10), ST_MakePointM(2, 2, 'Infinity'::float8), ST_MakePointM(3, 3, 20)]), 4326));
            """);

        var reader = CreateReader("measures", Reads.OnePass);
        var extent = await reader.GetExtentAsync(1, new FeatureQuery { IncludeM = true });

        extent.Should().Be(FeatureExtent.Create(1, 1, 3, 3, 4326));
        var sql = (await PreparedStatementsAsync()).Single(statement => statement.Contains("ST_Extent(", StringComparison.Ordinal));
        sql.Should().NotContain("ST_DumpPoints(", "extent calculations only require spatial coordinates");
    }

    [IntegrationTheory]
    [InlineData(100)]
    [InlineData(1001)]
    public async Task QueryAsync_MeasuredLines_OmitsOnlyGeometriesWithInfiniteMeasures(int limit)
    {
        _geometryType = MetadataV2GeometryType.LineString;
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.measures (id bigint PRIMARY KEY, name text NOT NULL, geom geometry);
            INSERT INTO {{_schema}}.measures VALUES
                (1, 'finite', ST_GeomFromText('LINESTRING M (1 1 10, 2 2 15, 3 3 20)', 4326)),
                (2, 'missing measure', ST_GeomFromText('LINESTRING ZM (1 1 4 10, 2 2 5 NaN, 3 3 6 20)', 4326)),
                (3, 'positive infinity', ST_SetSRID(ST_MakeLine(ARRAY[
                    ST_MakePointM(1, 1, 10), ST_MakePointM(2, 2, 'Infinity'::float8), ST_MakePointM(3, 3, 20)]), 4326)),
                (4, 'negative infinity', ST_SetSRID(ST_MakeLine(ARRAY[
                    ST_MakePoint(1, 1, 4, 10), ST_MakePoint(2, 2, 5, '-Infinity'::float8), ST_MakePoint(3, 3, 6, 20)]), 4326));
            """);

        var reader = CreateReader("measures", Reads.OnePass);
        var page = await reader.QueryAsync(1, new FeatureQuery { Limit = limit, IncludeZ = true, IncludeM = true });

        page.TotalCount.Should().Be(4);
        page.HasMoreResults.Should().BeFalse();
        page.Items.Select(item => item.Id).Should().Equal(1L, 2L, 3L, 4L);
        var wkb = new WKBReader();
        wkb.Read(page.Items[0].Geometry!).Coordinates[1].M.Should().Be(15);
        var missing = wkb.Read(page.Items[1].Geometry!).Coordinates;
        missing[1].Z.Should().Be(5);
        double.IsNaN(missing[1].M).Should().BeTrue();
        missing[2].M.Should().Be(20);
        page.Items[2].Geometry.Should().BeNull();
        page.Items[3].Geometry.Should().BeNull();
    }

    [IntegrationTheory]
    [InlineData(100)]
    [InlineData(1001)]
    public async Task QueryAsync_ExtremeFiniteOrdinates_PreservesPageAndOmitsNonFiniteGeometry(int limit)
    {
        _geometryType = MetadataV2GeometryType.LineString;
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.extremes (id bigint PRIMARY KEY, name text NOT NULL, geom geometry);
            INSERT INTO {{_schema}}.extremes VALUES
                (1, 'large x', ST_GeomFromText('LINESTRING (1e308 1, 1e308 2)', 4326)),
                (2, 'large negative', ST_GeomFromText('POINT (-1e308 -1e308)', 4326)),
                (3, 'late nan', ST_GeomFromText('LINESTRING (1 1, 2 NaN, 3 3)', 4326)),
                (4, 'ordinary', ST_GeomFromText('LINESTRING (1 1, 2 2)', 4326));
            """);

        var reader = CreateReader("extremes", Reads.OnePass);
        var page = await reader.QueryAsync(1, new FeatureQuery { Limit = limit });

        page.TotalCount.Should().Be(4);
        page.Items.Select(item => item.Id).Should().Equal(1L, 2L, 3L, 4L);
        var wkb = new WKBReader();
        wkb.Read(page.Items[0].Geometry!).Coordinate.X.Should().Be(1e308);
        wkb.Read(page.Items[1].Geometry!).Coordinate.Y.Should().Be(-1e308);
        page.Items[2].Geometry.Should().BeNull();
        wkb.Read(page.Items[3].Geometry!).Coordinates[1].Y.Should().Be(2);
        var sql = (await PreparedStatementsAsync()).Single(statement => statement.Contains("ST_AsBinary(", StringComparison.Ordinal));
        sql.Should().NotContain("ST_DumpPoints(", "ordinary XY reads do not request measures");
    }

    [IntegrationTest]
    public async Task QueryGeoServicesRawPointPageAsync_ExtremeFiniteOrdinates_PreservesCoordinates()
    {
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.extremes (id bigint PRIMARY KEY, name text NOT NULL, geom geometry);
            INSERT INTO {{_schema}}.extremes VALUES
                (1, 'large', ST_GeomFromText('POINT (1e308 1e308)', 4326)),
                (2, 'infinite', ST_SetSRID(ST_Point(0, 'Infinity'::float8), 4326));
            """);

        var reader = CreateReader("extremes", Reads.OnePass);
        var page = await reader.QueryGeoServicesRawPointPageAsync(1, new FeatureQuery { Limit = 100 });

        page.Items.Select(item => item.Id).Should().Equal(1L, 2L);
        page.Items[0].X.Should().Be(1e308);
        page.Items[0].Y.Should().Be(1e308);
        page.Items[1].X.Should().BeNull();
        page.Items[1].Y.Should().BeNull();
    }

    [IntegrationTheory]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(1001)]
    public async Task QueryAsync_QueuedPolygonFilter_SharesBoundsOnlyOnBoundedPages(int limit)
    {
        var query = await CreateSpatialQueryAsync(MetadataV2GeometryType.Polygon);
        SetAdmissionPressure(1);
        var reader = CreateReader("shapes", Reads.OnePass);
        var page = await reader.QueryAsync(1, query with { Limit = limit });

        page.TotalCount.Should().Be(153);
        page.Items.Should().HaveCount(Math.Min(limit, 153));
        page.Items.Should().OnlyContain(item => item.Id > 10 && item.Geometry != null);
        var sql = await PreparedGeometrySelectAsync();
        sql.Contains(OnePass, StringComparison.Ordinal).Should().Be(limit == 100);
        sql.Contains("::box3d", StringComparison.Ordinal).Should().Be(limit <= 1000);
    }

    private async Task<string> PreparedGeometrySelectAsync() =>
        (await PreparedStatementsAsync()).Single(statement => statement.Contains("ST_AsBinary(", StringComparison.Ordinal));

    [IntegrationTest]
    public async Task QueryAsync_WebMercator_ChecksFiniteCoordinatesOnceBeforeClamping()
    {
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.mixed (id bigint PRIMARY KEY, name text NOT NULL, geom geometry);
            INSERT INTO {{_schema}}.mixed VALUES
                (1, 'north', ST_GeomFromText('POINT ZM (1 90 33 44)', 4326)),
                (2, 'south', ST_GeomFromText('MULTIPOINT ((0 -90), (0 1))', 4326)),
                (3, 'clipped', ST_GeomFromText('LINESTRING (1 0, 1 90)', 4326)),
                (4, 'invalid', ST_SetSRID(ST_MakePoint(1, 'Infinity'::float8), 4326)),
                (5, 'missing', NULL);
            """);

        var reader = CreateReader("mixed", Reads.OnePass);
        var query = new FeatureQuery { OutputSrid = 3857, Limit = 100, IncludeZ = true, IncludeM = true };
        var page = await reader.QueryAsync(1, query);

        page.Items.Select(item => item.Id).Should().Equal(1L, 2L, 3L, 4L, 5L);
        var wkb = new WKBReader();
        var north = wkb.Read(page.Items[0].Geometry!).Coordinate;
        north.Y.Should().BeApproximately(20037508.343, 0.001);
        north.Z.Should().Be(33);
        north.M.Should().Be(44);
        wkb.Read(page.Items[1].Geometry!).EnvelopeInternal.MinY.Should().BeApproximately(-20037508.343, 0.001);
        wkb.Read(page.Items[2].Geometry!).EnvelopeInternal.MaxY.Should().BeApproximately(20037508.343, 0.001);
        page.Items.Skip(3).Should().OnlyContain(item => item.Geometry == null);

        var sql = (await PreparedStatementsAsync()).Single(statement => statement.Contains("ST_AsEWKB(", StringComparison.Ordinal));
        var guardCount = sql.Split("ST_3DPerimeter(", StringSplitOptions.None).Length - 1;
        sql.Should().NotContain("::box3d", "point sources should avoid a correlated subquery");
        guardCount.Should().Be(1,
            "the clamp reads the source many times but only needs one finite-geometry guard");
    }

    [IntegrationTheory]
    [InlineData(3857, null, "off")]
    [InlineData(4326, null, "on")]
    [InlineData(3857, 30, "on")]
    public async Task StreamRasterGeometryBatchesAsync_PointViewport_ScopesJitToStandaloneReprojection(
        int outputSrid, int? budgetSeconds, string expectedJit)
    {
        await fixture.ExecuteAsync($$"""
            CREATE VIEW {{_schema}}.observed_points AS
                SELECT id, name, CASE WHEN current_setting('jit') = '{{expectedJit}}' THEN geom END AS geom
                FROM {{_schema}}.points;
            """);
        var reader = CreateReader("observed_points", Reads.OnePass);
        var query = Viewport(49, 2) with
        {
            OutputSrid = outputSrid,
            ExcludeAttributes = true,
            Limit = null,
            Offset = 0,
            StatementBudget = budgetSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null
        };

        await using (var stream = reader.StreamRasterGeometryBatchesAsync(query, 5).GetAsyncEnumerator())
        {
            (await stream.MoveNextAsync()).Should().BeTrue();
            stream.Current.Should().HaveCount(5).And.OnlyContain(item => item.Geometry != null);
        }

        await AssertSessionRestoredAsync();
    }

    [IntegrationTest]
    public async Task StreamRasterGeometryBatchesAsync_InBoundsViewport_ProjectsOnlyOrdinaryPointsDirectly()
    {
        await CreateProjectionShapesAsync();
        var reader = CreateReader("shapes", Reads.OnePass);
        var query = Viewport(49, 2) with
        {
            OutputSrid = 3857,
            ExcludeAttributes = true,
            IncludeZ = true,
            IncludeM = true,
            Limit = null,
            Offset = 0
        };

        await using var stream = reader.StreamRasterGeometryBatchesAsync(query, 10).GetAsyncEnumerator();
        (await stream.MoveNextAsync()).Should().BeTrue();
        var page = stream.Current;
        page.Select(item => item.Id).Should().Equal(1L, 2L, 3L, 4L, 5L);
        var wkb = new WKBReader();
        var point = wkb.Read(page[0].Geometry!);
        point.SRID.Should().Be(3857);
        point.Coordinate.X.Should().BeApproximately(111319.491, 0.001);
        point.Coordinate.Y.Should().BeApproximately(111325.143, 0.001);
        var measured = wkb.Read(page[1].Geometry!).Coordinate;
        measured.Z.Should().Be(33);
        measured.M.Should().Be(44);
        page[2].Geometry.Should().BeNull();
        wkb.Read(page[3].Geometry!).EnvelopeInternal.MaxY.Should().BeApproximately(20037508.343, 0.001);
        wkb.Read(page[4].Geometry!).EnvelopeInternal.MaxY.Should().BeApproximately(20037508.343, 0.001);

        (await PreparedStatementsAsync()).Should().Contain(sql =>
            sql.Contains("THEN ST_Transform(\"geom\"::geometry, 3857)", StringComparison.Ordinal));
    }

    [IntegrationTheory]
    [InlineData(SpatialRelationship.Intersects, 90, 90)]
    [InlineData(SpatialRelationship.EnvelopeIntersects, SpatialConstants.WebMercatorMaxLatitude, 85.051129)]
    public async Task StreamRasterGeometryBatchesAsync_PolarOrCoarseViewport_ClampsPointLatitude(
        SpatialRelationship relationship, double north, double latitude)
    {
        // The float bounding box used by && can include points just beyond the exact northern edge.
        await fixture.ExecuteAsync(FormattableString.Invariant($$"""
            INSERT INTO {{_schema}}.points VALUES (902, 'polar', ST_SetSRID(ST_MakePoint(1, {{latitude}}), 4326));
            """));
        var reader = CreateReader("points", Reads.OnePass);
        var viewport = Viewport(49, 90);
        var query = viewport with
        {
            SpatialFilter = viewport.SpatialFilter!.Value with { EnvelopeMaxY = north, SpatialRelationship = relationship },
            OutputSrid = 3857,
            ExcludeAttributes = true,
            ObjectIds = [902L],
            Limit = null,
            Offset = 0
        };

        await using var stream = reader.StreamRasterGeometryBatchesAsync(query, 10).GetAsyncEnumerator();
        (await stream.MoveNextAsync()).Should().BeTrue();
        var point = new WKBReader().Read(stream.Current.Single().Geometry!);
        point.Coordinate.Y.Should().BeApproximately(20037508.343, 0.001);
    }

    [IntegrationTest]
    public async Task StreamRasterGeometryBatchesAsync_ExplicitNoop_PreservesPointOrdinates()
    {
        var reader = CreateReader("points", Reads.OnePass);
        var query = Viewport(49, 2) with
        {
            OutputSrid = 3857,
            ExcludeAttributes = true,
            ObjectIds = [52L],
            Limit = null,
            Offset = 0,
            OutputDatumTransformation = new DatumTransformationSelection
            {
                Name = "noop",
                FromSrid = 4326,
                ToSrid = 3857,
                ProjPipeline = "+proj=noop"
            }
        };

        await using var stream = reader.StreamRasterGeometryBatchesAsync(query, 10).GetAsyncEnumerator();
        (await stream.MoveNextAsync()).Should().BeTrue();
        var point = new WKBReader().Read(stream.Current.Single().Geometry!);
        point.Coordinate.X.Should().Be(1);
        point.Coordinate.Y.Should().Be(1);
    }

    private async Task CreateProjectionShapesAsync()
    {
        await fixture.ExecuteAsync($$"""
            CREATE TABLE {{_schema}}.shapes (id bigint PRIMARY KEY, name text NOT NULL, geom geometry);
            INSERT INTO {{_schema}}.shapes VALUES
                (1, 'point', ST_GeomFromText('POINT (1 1)', 4326)),
                (2, 'measured', ST_GeomFromText('POINT ZM (1 1 33 44)', 4326)),
                (3, 'invalid', ST_SetSRID(ST_MakePoint(1, 1, 'Infinity'::float8), 4326)),
                (4, 'polar', ST_GeomFromText('MULTIPOINT ((1 1), (1 90))', 4326)),
                (5, 'clipped', ST_GeomFromText('LINESTRING (1 1, 1 90)', 4326));
            """);
    }
}
