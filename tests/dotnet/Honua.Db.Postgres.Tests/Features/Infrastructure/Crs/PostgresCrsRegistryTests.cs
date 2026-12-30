// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Crs;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Polly.CircuitBreaker;

namespace Honua.Db.Postgres.Tests.Features.Infrastructure.Crs;

[Collection("Database")]
public sealed class PostgresCrsRegistryTests : IAsyncLifetime
{
    private const int TestSrid = 998999;
    private const int GeocentricTestSrid = 998998;
    private readonly PostgresFixture _fixture = new();
    private PostgresCrsRegistry? _registry;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        var connectionProvider = new PostgresDatabaseConnectionProvider(
            _fixture.DataSource,
            NullLogger<PostgresDatabaseConnectionProvider>.Instance);
        _registry = new PostgresCrsRegistry(connectionProvider, NullLogger<PostgresCrsRegistry>.Instance);
    }

    public async Task DisposeAsync()
    {
        await RemoveTestCrsAsync();
        await RemoveGeocentricTestCrsAsync();
        await _fixture.DisposeAsync();
    }

    [Fact]
    public async Task ResolveBySridAsync_WithEastNorthAxisOrder_ReturnsEastNorth()
    {
        await InsertTestCrsAsync();

        var definition = await _registry!.ResolveBySridAsync(TestSrid);

        definition.Should().NotBeNull();
        var crsDefinition = definition is { } d ? d : throw new InvalidOperationException("Expected a CRS definition.");
        crsDefinition.Srid.Should().Be(TestSrid);
        crsDefinition.AxisOrder.Should().Be(AxisOrder.EastNorth);
        crsDefinition.IsGeographic.Should().BeTrue();
    }

    [Fact]
    public async Task ResolveBySridAsync_WithGeocentricWkt_ReturnsProjectedDefinition()
    {
        await InsertGeocentricTestCrsAsync();

        var definition = await _registry!.ResolveBySridAsync(GeocentricTestSrid);

        definition.Should().NotBeNull();
        var crsDefinition = definition is { } d ? d : throw new InvalidOperationException("Expected a CRS definition.");
        crsDefinition.Srid.Should().Be(GeocentricTestSrid);
        crsDefinition.IsGeographic.Should().BeFalse();
        crsDefinition.AxisOrder.Should().Be(AxisOrder.EastNorth);
    }

    [Fact]
    public async Task DetermineAxisOrder_ForEveryInstalledEpsgCrs_MatchesTheEpsgCatalog()
    {
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT srid, srtext FROM public.spatial_ref_sys WHERE auth_name = 'EPSG' AND srid = auth_srid AND srid < 900000";
        var differences = new List<string>();
        var compared = 0;
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var (srid, wkt) = (reader.GetInt32(0), reader.GetString(1));
            var registered = PostgresCrsRegistry.DetermineAxisOrder(wkt, wkt.StartsWith("GEOGCS", StringComparison.Ordinal), srid);
            compared++;
            if (registered != EpsgAxisOrderCatalog.ResolveAxisOrder(srid))
            {
                differences.Add($"{srid}: {registered}");
            }
        }

        compared.Should().BeGreaterThan(5000);
        differences.Should().BeEmpty();
    }

    private async Task InsertTestCrsAsync()
    {
        const string srtext =
            "GEOGCRS[\"Test CRS\",DATUM[\"World Geodetic System 1984\",ELLIPSOID[\"WGS 84\",6378137,298.257223563]]," +
            "PRIMEM[\"Greenwich\",0],CS[ellipsoidal,2],AXIS[\"Longitude\",east],AXIS[\"Latitude\",north]," +
            "UNIT[\"degree\",0.0174532925199433]]";

        // Spatial_ref_sys is a database-global PostGIS table; route the upsert/delete
        // through the shared schema-mutation advisory lock so this parallelized collection
        // serializes its global writes instead of racing the catalog and deadlocking (40P01).
        await _fixture.ApplyGlobalSeedSqlAsync(
            """
            INSERT INTO spatial_ref_sys (srid, auth_name, auth_srid, srtext, proj4text)
            VALUES (@srid, 'EPSG', @srid, @srtext, '+proj=longlat +datum=WGS84 +no_defs')
            ON CONFLICT (srid) DO UPDATE
            SET auth_name = EXCLUDED.auth_name,
                auth_srid = EXCLUDED.auth_srid,
                srtext = EXCLUDED.srtext,
                proj4text = EXCLUDED.proj4text
            """,
            command =>
            {
                command.Parameters.AddWithValue("srid", TestSrid);
                command.Parameters.AddWithValue("srtext", srtext);
            });
    }

    private async Task RemoveTestCrsAsync()
    {
        await _fixture.ApplyGlobalSeedSqlAsync(
            "DELETE FROM spatial_ref_sys WHERE srid = @srid",
            command => command.Parameters.AddWithValue("srid", TestSrid));
    }

    private async Task InsertGeocentricTestCrsAsync()
    {
        const string srtext =
            "GEODCRS[\"Test Geocentric CRS\",DATUM[\"World Geodetic System 1984\",ELLIPSOID[\"WGS 84\",6378137,298.257223563]]," +
            "CS[Cartesian,3],AXIS[\"X\",geocentricX],AXIS[\"Y\",geocentricY],AXIS[\"Z\",geocentricZ],UNIT[\"metre\",1]]";

        await _fixture.ApplyGlobalSeedSqlAsync(
            """
            INSERT INTO spatial_ref_sys (srid, auth_name, auth_srid, srtext, proj4text)
            VALUES (@srid, 'EPSG', @srid, @srtext, '+proj=geocent +datum=WGS84 +no_defs')
            ON CONFLICT (srid) DO UPDATE
            SET auth_name = EXCLUDED.auth_name,
                auth_srid = EXCLUDED.auth_srid,
                srtext = EXCLUDED.srtext,
                proj4text = EXCLUDED.proj4text
            """,
            command =>
            {
                command.Parameters.AddWithValue("srid", GeocentricTestSrid);
                command.Parameters.AddWithValue("srtext", srtext);
            });
    }

    private async Task RemoveGeocentricTestCrsAsync()
    {
        await _fixture.ApplyGlobalSeedSqlAsync(
            "DELETE FROM spatial_ref_sys WHERE srid = @srid",
            command => command.Parameters.AddWithValue("srid", GeocentricTestSrid));
    }
}

public sealed class PostgresCrsRegistryOutageTests
{
    [UnitTest]
    public async Task ResolveBySridAsync_WhenConnectionProviderThrowsServiceUnavailableWithoutInner_Propagates()
    {
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        provider.OpenConnectionAsync(Arg.Any<CancellationToken>())
            .Returns<Task<System.Data.Common.DbConnection>>(_ =>
                Task.FromException<System.Data.Common.DbConnection>(new ServiceUnavailableException("Query admission slots exhausted.")));
        var registry = new PostgresCrsRegistry(provider, NullLogger<PostgresCrsRegistry>.Instance);

        var act = async () => await registry.ResolveBySridAsync(25832);

        await act.Should().ThrowAsync<ServiceUnavailableException>();
    }

    [UnitTest]
    public async Task ResolveBySridAsync_WhenConnectionProviderThrowsBrokenCircuit_Propagates()
    {
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        provider.OpenConnectionAsync(Arg.Any<CancellationToken>())
            .Returns<Task<System.Data.Common.DbConnection>>(_ =>
                Task.FromException<System.Data.Common.DbConnection>(new BrokenCircuitException("Circuit is open.")));
        var registry = new PostgresCrsRegistry(provider, NullLogger<PostgresCrsRegistry>.Instance);

        var act = async () => await registry.ResolveBySridAsync(32618);

        await act.Should().ThrowAsync<BrokenCircuitException>();
    }
}
