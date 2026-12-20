// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit;

namespace Honua.Server.Tests.Features.Admin.Routing;

internal sealed record RoutableNetworkTables(string EdgeTable, string VertexTable)
{
    public static RoutableNetworkTables ForDataset(string datasetId)
    {
        var suffix = datasetId.Replace('-', '_');
        return new RoutableNetworkTables($"public.edges_{suffix}", $"public.vertices_{suffix}");
    }

    public static async Task<RoutableNetworkTables> CreateAsync(WebAppFixture fixture, string datasetId)
    {
        var tables = ForDataset(datasetId);
        await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            CREATE TABLE {tables.VertexTable} (id bigint PRIMARY KEY, the_geom geometry(Point, 4326));
            CREATE TABLE {tables.EdgeTable} (
                gid bigint PRIMARY KEY,
                source bigint,
                target bigint,
                cost double precision,
                reverse_cost double precision,
                the_geom geometry(LineString, 4326));
            """;
        await command.ExecuteNonQueryAsync();
        return tables;
    }

    // Edge n runs from vertex n to vertex n + 1 along the x axis, costs n and is one-way.
    public async Task AddOneWayChainAsync(WebAppFixture fixture, int edgeCount)
    {
        await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            INSERT INTO {VertexTable} (id, the_geom)
            SELECT n, ST_SetSRID(ST_MakePoint(n, 0), 4326) FROM generate_series(1, {edgeCount + 1}) AS n;
            INSERT INTO {EdgeTable} (gid, source, target, cost, reverse_cost, the_geom)
            SELECT n, n, n + 1, n, -1, ST_SetSRID(ST_MakeLine(ST_MakePoint(n, 0), ST_MakePoint(n + 1, 0)), 4326)
            FROM generate_series(1, {edgeCount}) AS n;
            """;
        await command.ExecuteNonQueryAsync();
    }

    public async Task ClearCostAsync(WebAppFixture fixture, long edgeGid, string costColumn)
    {
        await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE {EdgeTable} SET {costColumn} = NULL WHERE gid = {edgeGid};";
        await command.ExecuteNonQueryAsync();
    }
}
