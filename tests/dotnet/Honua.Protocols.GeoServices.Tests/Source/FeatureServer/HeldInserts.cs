// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Infrastructure;
using Npgsql;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

// Lets every request read the table but holds back its inserts, so two requests can both finish looking a row up
// before either of them adds it. The second one either reaches its insert too, or queues behind the first.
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
        await WaitForAsync(waiters: 1, TimeSpan.FromSeconds(20));
        await WaitForAsync(waiters: 2, TimeSpan.FromSeconds(2));
        await _transaction.CommitAsync();
    }

    // The advisory lock held by the one request that has reached its insert.
    public async Task<long> ReadAdvisoryLockOfTheWaiterAsync()
    {
        (await WaitForAsync(waiters: 1, TimeSpan.FromSeconds(20))).Should().BeTrue("the request should reach its insert");
        await using var command = new NpgsqlCommand(
            """
            SELECT (held.classid::bigint << 32) | held.objid::bigint
            FROM pg_locks held
            WHERE held.locktype = 'advisory' AND held.granted AND held.objsubid = 1
              AND pg_backend_pid() = ANY(pg_blocking_pids(held.pid))
            """,
            _connection,
            _transaction);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<bool> WaitForAsync(long waiters, TimeSpan limit)
    {
        var deadline = DateTime.UtcNow + limit;
        while (await CountWaitersAsync() < waiters)
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }

            await Task.Delay(50);
        }

        return true;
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
