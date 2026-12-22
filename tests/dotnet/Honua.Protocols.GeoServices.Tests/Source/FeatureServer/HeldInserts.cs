// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Infrastructure;
using Npgsql;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

// Lets every request read the table but holds back its inserts, so two requests can both finish looking a row up
// before either of them adds it.
internal sealed class HeldInserts : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;

    private HeldInserts(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    public static async Task<HeldInserts> OnAsync(WebAppFixture fixture, string table)
    {
        var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!);
        var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand($"LOCK TABLE {table} IN SHARE MODE", connection, transaction);
        await command.ExecuteNonQueryAsync();
        return new HeldInserts(connection, transaction);
    }

    public async Task ReleaseOnceBothWaitAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (await CountWaitersAsync() < 2)
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "both requests should reach their write");
            await Task.Delay(50);
        }

        await _transaction.CommitAsync();
    }

    // The lock holder blocks one request, which can itself block the other.
    private async Task<long> CountWaitersAsync()
    {
        await using var command = new NpgsqlCommand(
            """
            WITH RECURSIVE waiting(pid) AS (
                SELECT activity.pid FROM pg_stat_activity activity WHERE pg_backend_pid() = ANY(pg_blocking_pids(activity.pid))
                UNION
                SELECT activity.pid FROM pg_stat_activity activity JOIN waiting ON waiting.pid = ANY(pg_blocking_pids(activity.pid)))
            SELECT count(*) FROM waiting
            """,
            _connection,
            _transaction);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync()
    {
        await _transaction.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
