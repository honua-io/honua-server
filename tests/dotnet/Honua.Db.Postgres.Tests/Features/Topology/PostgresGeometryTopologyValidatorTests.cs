// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Geometry;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using NetTopologySuite.IO;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Topology;

[Collection("Database")]
public sealed class PostgresGeometryTopologyValidatorTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task ValidateTopologies_OneConnectionPreservesOrderedResultsAcrossChunks()
    {
        await using var setup = new NpgsqlConnection(fixture.ConnectionString);
        await setup.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT ST_AsBinary(ST_GeomFromText('POLYGON((0 0,2 0,2 2,0 2,0 0))')),
                   ST_AsBinary(ST_GeomFromText('POLYGON((0 0,2 2,2 0,0 2,0 0))'))
            """, setup);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var valid = reader.GetFieldValue<byte[]>(0);
        var invalid = reader.GetFieldValue<byte[]>(1);

        var opened = 0;
        var validator = new PostgresGeometryTopologyValidator(ConnectionProvider(() => opened++));
        var wkbs = Enumerable.Range(0, 300).Select(index => index % 2 == 0 ? valid : invalid).ToArray();

        var results = await validator.ValidateTopologiesAsync(wkbs);

        Assert.Equal(300, results.Count);
        Assert.Equal(1, opened);
        for (var index = 0; index < results.Count; index++)
        {
            Assert.Equal(index % 2 == 0, results[index].IsValid);
        }
    }

    // A hole that reaches past its shell: the structure rule keeps the shell minus the hole (75 square units),
    // where the linework rule would also turn the part of the hole outside the shell into new area.
    [IntegrationTest]
    public async Task RepairAsync_HoleReachingPastItsShell_NeverGainsArea()
    {
        var validator = new PostgresGeometryTopologyValidator(ConnectionProvider(() => { }));
        var holeReachingOut = new WKBWriter().Write(new WKTReader().Read(
            "POLYGON ((0 0, 10 0, 10 10, 0 10, 0 0), (5 -5, 15 -5, 15 5, 5 5, 5 -5))"));

        var repaired = await validator.RepairAsync(holeReachingOut);

        Assert.True(repaired.Success, repaired.ErrorMessage);
        Assert.Equal(75, new WKBReader().Read(repaired.RepairedWkb!).Area, 9);
    }

    [IntegrationTest]
    public async Task RepairedWhenInvalid_ValidMeasuredLine_KeepsItsMeasures()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT ST_AsText({GeometryRepairSql.RepairedWhenInvalid("ST_GeomFromText('LINESTRING M (0 0 1, 1 1 2)')")})",
            connection);

        Assert.Equal("LINESTRING M (0 0 1,1 1 2)", (string?)await command.ExecuteScalarAsync());
    }

    private IAdoNetDatabaseConnectionProvider ConnectionProvider(Action onOpen)
    {
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        provider.OpenConnectionAsync(Arg.Any<CancellationToken>()).Returns(async call =>
        {
            onOpen();
            var connection = new NpgsqlConnection(fixture.ConnectionString);
            await connection.OpenAsync(call.Arg<CancellationToken>());
            return (DbConnection)connection;
        });
        return provider;
    }
}
