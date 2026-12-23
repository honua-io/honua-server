// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Infrastructure;
using Npgsql;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

// A transaction of somebody else that requests have to wait for until the test commits it.
internal sealed class HeldTransaction : IAsyncDisposable
{
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;

    private HeldTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    // Lets every request read the table but holds back its inserts, so two requests can both finish looking a row up
    // before either of them adds it. The second one either reaches its insert too, or queues behind the first.
    public static Task<HeldTransaction> HoldInsertsAsync(WebAppFixture fixture, string table)
        => BeginAsync(fixture, $"LOCK TABLE {table} IN SHARE MODE");

    public static async Task<HeldTransaction> BeginAsync(WebAppFixture fixture, string sql, params object[] values)
    {
        var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!);
        var transaction = await connection.BeginTransactionAsync();
        var held = new HeldTransaction(connection, transaction);
        await held.ExecuteAsync(sql, values);
        return held;
    }

    public async Task ExecuteAsync(string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, _connection, _transaction);
        foreach (var value in values)
        {
            command.Parameters.AddWithValue(value);
        }

        await command.ExecuteNonQueryAsync();
    }

    public async Task WaitForARequestAsync()
        => (await WaitForAsync(waiters: 1, TimeSpan.FromSeconds(20))).Should().BeTrue("the request should wait for this transaction");

    public async Task CommitOnceARequestWaitsAsync()
    {
        await WaitForARequestAsync();
        await _transaction.CommitAsync();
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
        return (await command.ExecuteScalarAsync()).Should().BeOfType<long>("an upsert that adds a key should hold a lock").Subject;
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
