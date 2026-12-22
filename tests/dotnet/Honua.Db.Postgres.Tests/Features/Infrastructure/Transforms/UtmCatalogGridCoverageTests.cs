// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Tiles;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Transforms;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Infrastructure.Transforms;

[Collection("Database")]
public sealed class UtmCatalogGridCoverageTests : IAsyncLifetime
{
    private const int Wgs84Srid = 4326;
    private const int NorthBaseSrid = 32600;
    private const int SouthBaseSrid = 32700;
    private const double ZoneHalfWidthDegrees = 3.0;
    private const double MidLatitude = 45.0;
    private const double HighLatitude = 80.0;

    private readonly PostgresFixture _fixture = new();
    private PostGisCoordinateTransformService? _service;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        var connectionProvider = new PostgresDatabaseConnectionProvider(
            _fixture.DataSource,
            NullLogger<PostgresDatabaseConnectionProvider>.Instance);
        _service = new PostGisCoordinateTransformService(
            connectionProvider,
            NullLogger<PostGisCoordinateTransformService>.Instance);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    // protects=generated UTM catalogue grids cover their zone at the coarsest level (level 1, as in the OGC UTM template); fails_when=the false-northing shift or template origin leaves a PROJ-projected zone position outside the coarsest tile matrix; no_claim=coverage at deeper levels or outside the zone's +/-3 degree band
    [IntegrationTheory]
    [InlineData(1, 'N')]
    [InlineData(33, 'N')]
    [InlineData(60, 'N')]
    [InlineData(33, 'S')]
    [InlineData(60, 'S')]
    public async Task TryGetGeometry_UtmCatalogGridCoarsestLevel_CoversProjectedZonePositions(int zone, char hemisphere)
    {
        var gridId = string.Create(CultureInfo.InvariantCulture, $"UTM{zone:00}{hemisphere}WGS84Quad");
        var zoneSrid = (hemisphere == 'N' ? NorthBaseSrid : SouthBaseSrid) + zone;
        var registry = new TileMatrixSetRegistry(new TileMatrixSetDefinitionOptions { Catalog = [gridId] });
        registry.TryGetGeometry(gridId, maxLevel: 0, out var geometry).Should().BeTrue();
        geometry!.Srid.Should().Be(zoneSrid);
        var extent = CoarsestLevelExtent(geometry);

        foreach (var (longitude, latitude) in ZonePositions(zone, hemisphere))
        {
            var projected = await _service!.TransformPointAsync(longitude, latitude, Wgs84Srid, zoneSrid);
            projected.Should().NotBeNull();
            var (x, y) = projected!.Value;
            x.Should().BeInRange(extent.XMin, extent.XMax, $"easting of ({longitude}, {latitude}) in {gridId}");
            y.Should().BeInRange(extent.YMin, extent.YMax, $"northing of ({longitude}, {latitude}) in {gridId}");
        }
    }

    private static TileBounds CoarsestLevelExtent(GridGeometry geometry)
    {
        var level = geometry.Levels.MinBy(candidate => candidate.Level);
        var width = level.CellSize * geometry.TileWidth * level.MatrixWidth;
        var height = level.CellSize * geometry.TileHeight * level.MatrixHeight;
        return new TileBounds(geometry.TopLeftX, geometry.TopLeftY - height, geometry.TopLeftX + width, geometry.TopLeftY);
    }

    private static IEnumerable<(double Longitude, double Latitude)> ZonePositions(int zone, char hemisphere)
    {
        var centralMeridian = -183.0 + (6.0 * zone);
        var sign = hemisphere == 'N' ? 1.0 : -1.0;
        yield return (centralMeridian, 0.0);
        yield return (centralMeridian - ZoneHalfWidthDegrees, sign * MidLatitude);
        yield return (centralMeridian + ZoneHalfWidthDegrees, sign * MidLatitude);
        yield return (centralMeridian, sign * HighLatitude);
    }
}
