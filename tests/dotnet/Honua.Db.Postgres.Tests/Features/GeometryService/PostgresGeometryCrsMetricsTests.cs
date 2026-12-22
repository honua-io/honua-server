// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.GeometryService;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Tests.Features.GeometryService;

[Collection("Database")]
public sealed class PostgresGeometryCrsMetricsTests : IAsyncLifetime
{
    private const int CartesianSrid = 998996;
    private const int EllipsoidalSrid = 998995;
    private const int GeoccsSrid = 998994;

    private readonly PostgresFixture _fixture = new();
    private PostgresGeometryOperationService? _service;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        var connectionProvider = new PostgresDatabaseConnectionProvider(
            _fixture.DataSource,
            NullLogger<PostgresDatabaseConnectionProvider>.Instance);
        _service = new PostgresGeometryOperationService(connectionProvider);
    }

    public async Task DisposeAsync()
    {
        await RemoveAsync(CartesianSrid);
        await RemoveAsync(EllipsoidalSrid);
        await RemoveAsync(GeoccsSrid);
        await _fixture.DisposeAsync();
    }

    [Fact]
    public async Task AreaAsync_CartesianGeodcrs_UsesPlanarMeters()
    {
        await InsertAsync(
            CartesianSrid,
            "GEODCRS[\"Test Geocentric\",DATUM[\"World Geodetic System 1984\",ELLIPSOID[\"WGS 84\",6378137,298.257223563]]," +
            "CS[Cartesian,3],AXIS[\"X\",geocentricX],AXIS[\"Y\",geocentricY],AXIS[\"Z\",geocentricZ],UNIT[\"metre\",1]]",
            "+proj=geocent +datum=WGS84 +units=m +no_defs");

        var area = await _service!.AreaAsync(UnitSquareWkb(), CartesianSrid);

        area.Should().BeApproximately(1d, 1e-9);
    }

    [Fact]
    public async Task AreaAsync_Wkt1Geoccs_UsesPlanarMeters()
    {
        await InsertAsync(
            GeoccsSrid,
            "GEOCCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"metre\",1]]",
            "+units=m +no_defs");

        var area = await _service!.AreaAsync(UnitSquareWkb(), GeoccsSrid);

        area.Should().BeApproximately(1d, 1e-9);
    }

    [Fact]
    public async Task AreaAsync_EllipsoidalGeodcrs_UsesGeography()
    {
        await InsertAsync(
            EllipsoidalSrid,
            "GEODCRS[\"Test Geographic\",DATUM[\"World Geodetic System 1984\",ELLIPSOID[\"WGS 84\",6378137,298.257223563]]," +
            "CS[ellipsoidal,2],AXIS[\"longitude\",east],AXIS[\"latitude\",north],UNIT[\"degree\",0.0174532925199433]]",
            "+proj=longlat +datum=WGS84 +no_defs");

        var area = await _service!.AreaAsync(UnitSquareWkb(), EllipsoidalSrid);

        // A 1°×1° patch at the origin is about 1.2e10 m² on the spheroid.
        // The planar branch would return 1, or the degree-unit factor squared.
        area.Should().BeGreaterThan(1e9);
    }

    [Fact]
    public async Task ProjectAsync_Nad83SouthPoleToWebMercator_ClampsLatitude()
    {
        // POINT(0 -90) is outside the Web Mercator domain. The latitude is clamped
        // before ST_Transform, so Y is the mercator limit rather than an error or a
        // pole overflow. 4269 is geographic but is not EPSG:4326.
        var wkb = new WKBWriter().Write(new Point(0, -90));

        var projected = await _service!.ProjectAsync(wkb, 4269, 3857);

        var result = (Point)new WKBReader().Read(projected);
        double.IsFinite(result.Y).Should().BeTrue();
        result.X.Should().BeApproximately(0, 1e-4);
        result.Y.Should().BeApproximately(-20037508.34, 0.05);
    }

    [Fact]
    public async Task BufferAsync_PlanarOnWebMercator_BuffersGroundMetres()
    {
        var center = GeodesicTestOracle.LonLatToWebMercator(-122, 45);
        var wkb = new WKBWriter().Write(new Point(center.X, center.Y));

        var buffered = new WKBReader().Read(await _service!.BufferAsync(wkb, 3857, 152.4, geodesic: false));

        buffered.Coordinates
            .Select(coordinate => GeodesicTestOracle.VincentyMeters((-122, 45), GeodesicTestOracle.WebMercatorToLonLat(coordinate.X, coordinate.Y)))
            .Should().OnlyContain(radius => Math.Abs(radius - 152.4) <= 1.524, "500 ft is 152.4 m on the ground at 45N, not 152.4 Mercator metres");
    }

    [Theory]
    [InlineData(4326, false)]
    [InlineData(4326, true)]
    public async Task ProjectToBufferPlaneAsync_PointsOnBothSidesOfTheAntimeridian_AreAsCloseAsOnTheGround(int srid, bool geodesic)
    {
        var points = new MultiPoint([new Point(179.999, 0), new Point(-179.999, 0)]);

        var plane = await _service!.ProjectToBufferPlaneAsync(new WKBWriter().Write(points), srid, geodesic);

        plane.MetersPerUnit.Should().Be(1);
        new WKBReader().Read(plane.Wkb).EnvelopeInternal.Width.Should().BeApproximately(222.6, 1);
    }

    [Fact]
    public async Task ProjectToBufferPlaneAsync_PlanarOnWebMercator_MeasuresGroundMetres()
    {
        var center = GeodesicTestOracle.LonLatToWebMercator(-122, 60);
        var line = new LineString([new Coordinate(center.X, center.Y), new Coordinate(center.X + 200, center.Y)]);

        var plane = await _service!.ProjectToBufferPlaneAsync(new WKBWriter().Write(line), 3857, geodesic: false);

        new WKBReader().Read(plane.Wkb).Length.Should().BeApproximately(100, 1);
    }

    [Fact]
    public async Task ProjectToBufferPlaneAsync_ProjectedInFeet_KeepsTheInputAndReportsItsUnit()
    {
        var wkb = new WKBWriter().Write(new Point(6_000_000, 2_000_000));

        var plane = await _service!.ProjectToBufferPlaneAsync(wkb, 2227, geodesic: false);

        plane.Wkb.Should().Equal(wkb);
        plane.MetersPerUnit.Should().BeApproximately(1200d / 3937d, 1e-9);
    }

    [Fact]
    public async Task AreaAsync_WebMercatorSquareOfOneGroundKilometre_IsOneMillionSquareMetres()
    {
        var south = GeodesicTestOracle.LonLatToWebMercator(0, 45);
        var side = 1000 / Math.Cos(Math.PI / 4);
        var square = new Polygon(new LinearRing(
        [
            new Coordinate(south.X, south.Y),
            new Coordinate(south.X + side, south.Y),
            new Coordinate(south.X + side, south.Y + side),
            new Coordinate(south.X, south.Y + side),
            new Coordinate(south.X, south.Y),
        ]));

        var area = await _service!.AreaAsync(new WKBWriter().Write(square), 3857);

        area.Should().BeApproximately(1_000_000, 10_000, "planar Mercator area at 45N would be about 2,000,000 m²");
    }

    private async Task InsertAsync(int srid, string srtext, string proj4text)
    {
        await _fixture.ApplyGlobalSeedSqlAsync(
            """
            INSERT INTO spatial_ref_sys (srid, auth_name, auth_srid, srtext, proj4text)
            VALUES (@srid, 'EPSG', @srid, @srtext, @proj4text)
            ON CONFLICT (srid) DO UPDATE
            SET auth_name = EXCLUDED.auth_name,
                auth_srid = EXCLUDED.auth_srid,
                srtext = EXCLUDED.srtext,
                proj4text = EXCLUDED.proj4text
            """,
            command =>
            {
                command.Parameters.AddWithValue("srid", srid);
                command.Parameters.AddWithValue("srtext", srtext);
                command.Parameters.AddWithValue("proj4text", proj4text);
            });
    }

    private async Task RemoveAsync(int srid)
    {
        await _fixture.ApplyGlobalSeedSqlAsync(
            "DELETE FROM spatial_ref_sys WHERE srid = @srid",
            command => command.Parameters.AddWithValue("srid", srid));
    }

    private static byte[] UnitSquareWkb()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)1);
        writer.Write(3);
        writer.Write(1);
        writer.Write(5);
        WriteCoord(writer, 0d, 0d);
        WriteCoord(writer, 1d, 0d);
        WriteCoord(writer, 1d, 1d);
        WriteCoord(writer, 0d, 1d);
        WriteCoord(writer, 0d, 0d);
        writer.Flush();
        return stream.ToArray();
    }

    private static void WriteCoord(BinaryWriter writer, double x, double y)
    {
        writer.Write(x);
        writer.Write(y);
    }
}
