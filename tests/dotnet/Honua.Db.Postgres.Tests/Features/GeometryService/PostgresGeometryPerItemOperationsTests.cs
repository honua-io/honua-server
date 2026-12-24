// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.GeometryService.Abstractions;
using Honua.Db.Postgres.Features.GeometryService;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.GeometryService;

[Collection("Database")]
public sealed class PostgresGeometryPerItemOperationsTests : IAsyncLifetime
{
    private static readonly byte[][] _squares = [.. Enumerable.Range(1, 120).Select(static side => Square(side * 0.01))];

    private readonly PostgresFixture _fixture = new();
    private PostgresGeometryOperationService _service = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _service = new PostgresGeometryOperationService(new PostgresDatabaseConnectionProvider(
            _fixture.DataSource,
            NullLogger<PostgresDatabaseConnectionProvider>.Instance));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Fact]
    public async Task ProjectManyAsync_ReturnsEachSingleResultInInputOrder()
    {
        var projected = await _service.ProjectManyAsync(_squares, new ProjectionSrids(4326, 3857));

        projected.Should().HaveCount(_squares.Length);
        for (var i = 0; i < _squares.Length; i++)
        {
            projected[i].Should().Equal(await _service.ProjectAsync(_squares[i], 4326, 3857));
        }

        var widths = projected.Select(static wkb => new WKBReader().Read(wkb).EnvelopeInternal.Width);
        widths.Should().BeInAscendingOrder();
    }

    [Theory]
    [InlineData(4326, 111_319.4908 * 110_574.3886)]
    [InlineData(2227, 0.3048006 * 0.3048006)]
    public async Task AreaManyAsync_ReturnsSquareMetersInInputOrder(int srid, double squareMetersPerSquareUnit)
    {
        var areas = await _service.AreaManyAsync(_squares, srid);

        areas.Should().HaveCount(_squares.Length);
        for (var i = 0; i < _squares.Length; i++)
        {
            var side = (i + 1) * 0.01;
            var expected = side * side * squareMetersPerSquareUnit;
            areas[i].Should().BeApproximately(expected, expected * 1e-3);
        }
    }

    [Theory]
    [InlineData(4326, 111_319.4908)]
    [InlineData(2227, 0.3048006)]
    public async Task LengthManyAsync_ReturnsMetersInInputOrder(int srid, double metersPerUnitAlongX)
    {
        double[] lengths = [.. Enumerable.Range(1, 120).Select(static item => item * 0.01)];

        var measured = await _service.LengthManyAsync([.. lengths.Select(LineAlongX)], srid);

        measured.Should().HaveCount(lengths.Length);
        for (var i = 0; i < lengths.Length; i++)
        {
            var expected = lengths[i] * metersPerUnitAlongX;
            measured[i].Should().BeApproximately(expected, expected * 1e-5);
        }
    }

    [Fact]
    public async Task ManyOperations_WithoutItems_ReturnNothing()
    {
        (await _service.ProjectManyAsync([], new ProjectionSrids(4326, 3857))).Should().BeEmpty();
        (await _service.AreaManyAsync([], 4326)).Should().BeEmpty();
        (await _service.LengthManyAsync([], 4326)).Should().BeEmpty();
    }

    [Fact]
    public async Task ProjectManyAsync_OneUnprojectableItem_FailsAsThatItemAlone()
    {
        const double latitudeBeyondThePole = 100;
        var unprojectable = new WKBWriter().Write(new Point(0, latitudeBeyondThePole));
        var alone = await FluentActions.Awaiting(() => _service.ProjectAsync(unprojectable, 4326, 32631))
            .Should().ThrowAsync<PostgresException>();

        var together = await FluentActions
            .Awaiting(() => _service.ProjectManyAsync([Square(1), unprojectable], new ProjectionSrids(4326, 32631)))
            .Should().ThrowAsync<PostgresException>();

        together.Which.SqlState.Should().Be(alone.Which.SqlState);
        together.Which.MessageText.Should().Be(alone.Which.MessageText);
    }

    private static byte[] LineAlongX(double length)
        => new WKBWriter().Write(new LineString([new Coordinate(0, 0), new Coordinate(length, 0)]));

    private static byte[] Square(double side)
        => new WKBWriter().Write(new Polygon(new LinearRing(
        [
            new Coordinate(0, 0),
            new Coordinate(side, 0),
            new Coordinate(side, side),
            new Coordinate(0, side),
            new Coordinate(0, 0),
        ])));
}
