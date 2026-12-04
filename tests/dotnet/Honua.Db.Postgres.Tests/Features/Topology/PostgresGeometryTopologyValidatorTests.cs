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

    // GEOS older than 3.10 runs the ring-by-ring form, so it is checked on every PostGIS image against the shape the
    // native structure method produces on GEOS 3.14, and against the native method itself where GEOS has it.
    [IntegrationTheory]
    [InlineData(
        "POLYGON ((0 0, 10 0, 10 10, 0 10, 0 0), (5 -5, 15 -5, 15 5, 5 5, 5 -5))",
        "POLYGON ((0 10, 10 10, 10 5, 5 5, 5 0, 0 0, 0 10))",
        75)]
    [InlineData(
        "MULTIPOLYGON (((0 0, 20 0, 20 20, 0 20, 0 0), (5 5, 15 5, 15 15, 5 15, 5 5)), ((8 8, 12 8, 12 12, 8 12, 8 8)), ((30 0, 40 10, 40 0, 30 10, 30 0)))",
        "MULTIPOLYGON (((35 5, 30 0, 30 10, 35 5)), ((40 0, 35 5, 40 10, 40 0)), ((20 0, 0 0, 0 20, 20 20, 20 0), (5 15, 5 5, 15 5, 15 15, 5 15)), ((12 12, 12 8, 8 8, 8 12, 12 12)))",
        366)]
    [InlineData(
        "POLYGON ((0 0, 10 0, 10 10, 0 10, 0 0), (0 2, 4 2, 4 6, 0 6, 0 2))",
        "POLYGON ((0 2, 4 2, 4 6, 0 6, 0 10, 10 10, 10 0, 0 0, 0 2))",
        84)]
    [InlineData(
        "MULTIPOLYGON (((0 0, 4 0, 4 4, 0 4, 0 0)), ((10 0, 14 0, 14 4, 10 4, 10 0), (11 1, 13 1, 13 3, 11 3, 11 1)), ((20 0, 24 4, 24 0, 20 4, 20 0)))",
        "MULTIPOLYGON (((4 4, 4 0, 0 0, 0 4, 4 4)), ((14 0, 10 0, 10 4, 14 4, 14 0), (11 3, 11 1, 13 1, 13 3, 11 3)), ((22 2, 20 0, 20 4, 22 2)), ((24 0, 22 2, 24 4, 24 0)))",
        36)]
    [InlineData(
        "MULTIPOLYGON (((0 0, 10 0, 10 10, 0 10, 0 0)), ((5 5, 15 5, 15 15, 5 15, 5 5)))",
        "POLYGON ((0 10, 5 10, 5 15, 15 15, 15 5, 10 5, 10 0, 0 0, 0 10))",
        175)]
    [InlineData(
        "POLYGON ((0 0, 10 10, 10 0, 0 10, 0 0))",
        "MULTIPOLYGON (((5 5, 10 10, 10 0, 5 5)), ((0 0, 0 10, 5 5, 0 0)))",
        50)]
    [InlineData(
        "POLYGON ((0 0, 20 0, 20 20, 0 20, 0 0), (2 2, 18 2, 18 18, 2 18, 2 2), (5 5, 15 5, 15 15, 5 15, 5 5))",
        "POLYGON ((0 20, 20 20, 20 0, 0 0, 0 20), (2 2, 18 2, 18 18, 2 18, 2 2))",
        144)]
    [InlineData(
        "POLYGON ((0 0, 10 0, 10 10, 0 10, 0 0), (0 0, 10 0, 10 10, 0 10, 0 0))",
        "POLYGON EMPTY",
        0)]
    public async Task StructureRepairByRings_InvalidPolygon_MatchesTheStructureMethod(
        string invalidWkt, string structureWkt, double structureArea)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"""
            SELECT ST_Area(repaired), ST_SRID(repaired), ST_IsValid(repaired),
                   ST_IsEmpty(ST_SymDifference(repaired, expected)),
                   NOT geos_has_structure OR ST_IsEmpty(ST_SymDifference(ST_MakeValid(invalid, 'method=structure'), expected))
            FROM (SELECT ST_GeomFromText($1, 4326) AS invalid, ST_GeomFromText($2, 4326) AS expected,
                         {GeometryRepairSql.GeosSupportsStructureMethod} AS geos_has_structure) AS input,
                 LATERAL (SELECT {GeometryRepairSql.StructureRepairByRings("input.invalid")} AS repaired) AS result
            """,
            connection);
        command.Parameters.Add(new NpgsqlParameter { Value = invalidWkt });
        command.Parameters.Add(new NpgsqlParameter { Value = structureWkt });
        await using var reader = await command.ExecuteReaderAsync();

        Assert.True(await reader.ReadAsync());
        Assert.Equal(structureArea, reader.GetDouble(0), 9);
        Assert.Equal(4326, reader.GetInt32(1));
        Assert.True(reader.GetBoolean(2), "the repair is valid");
        Assert.True(reader.GetBoolean(3), "the repair covers exactly the structure-method shape");
        Assert.True(reader.GetBoolean(4), "native structure repair, where GEOS has it, covers the same shape");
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
