// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.AuditLog.Export;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.AuditLog;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.AuditLog;

[Collection("Database")]
public sealed class PostgresAuditLogRetentionPrunerTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task PruneAsync_RemovesExpiredHeadRows_RetainsRecent_AndChainStillVerifies()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogRetentionPrunerTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = KeyedSink(schema);

            var now = DateTimeOffset.UtcNow;
            // Insert oldest-first so audit_id order matches timestamp order.
            await sink.RecordAsync(Event("old-0") with { Timestamp = now.AddDays(-120) });
            await sink.RecordAsync(Event("old-1") with { Timestamp = now.AddDays(-100) });
            await sink.RecordAsync(Event("recent-0") with { Timestamp = now.AddDays(-10) });
            await sink.RecordAsync(Event("recent-1") with { Timestamp = now.AddDays(-1) });

            var pruner = new PostgresAuditLogRetentionPruner(
                Provider(schema), NullLogger<PostgresAuditLogRetentionPruner>.Instance, schema);

            var removed = await pruner.PruneAsync(
                new AuditRetentionPolicy { RetentionWindow = TimeSpan.FromDays(90) },
                CancellationToken.None);

            removed.Should().Be(2, "the two records older than 90 days are expired");

            var survivors = await ReadCorrelationIdsAsync(schema);
            survivors.Should().ContainInOrder("recent-0", "recent-1");
            survivors.Should().NotContain(new[] { "old-0", "old-1" });

            // Pruning a contiguous head prefix must not break the hash chain: the
            // first surviving row becomes the new genesis (its prev_hash is not
            // checked), so verification still passes.
            var report = await KeyedVerifier(schema).VerifyAsync();
            report.Verified.Should().BeTrue("a head-prefix prune preserves chain integrity");
            report.RowsChecked.Should().Be(2);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task PruneAsync_SmallBatchSize_DeletesExpiredPrefixAcrossMultipleBatches_AndRestoresGuard()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogRetentionPrunerTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = KeyedSink(schema);

            var now = DateTimeOffset.UtcNow;
            // Five expired rows force several passes when the batch size is 2.
            for (var i = 0; i < 5; i++)
            {
                await sink.RecordAsync(Event($"old-{i}") with { Timestamp = now.AddDays(-200 + i) });
            }

            await sink.RecordAsync(Event("recent-0") with { Timestamp = now.AddDays(-5) });
            await sink.RecordAsync(Event("recent-1") with { Timestamp = now.AddDays(-1) });

            // batchSize = 2 -> the 5 expired rows are removed over three short
            // transactions (2 + 2 + 1) rather than one table-locking sweep.
            var pruner = new PostgresAuditLogRetentionPruner(
                Provider(schema), NullLogger<PostgresAuditLogRetentionPruner>.Instance, schema, batchSize: 2);

            var removed = await pruner.PruneAsync(
                new AuditRetentionPolicy { RetentionWindow = TimeSpan.FromDays(90) },
                CancellationToken.None);

            removed.Should().Be(5, "all five records older than 90 days are expired");

            var survivors = await ReadCorrelationIdsAsync(schema);
            survivors.Should().ContainInOrder("recent-0", "recent-1");
            survivors.Should().HaveCount(2);

            // Chunked head-prefix pruning still leaves the surviving chain verifiable.
            var report = await KeyedVerifier(schema).VerifyAsync();
            report.Verified.Should().BeTrue("a chunked head-prefix prune preserves chain integrity");
            report.RowsChecked.Should().Be(2);

            // The append-only DELETE guard must be re-enabled after every batch, so
            // an ordinary delete is once again a no-op once pruning completes.
            await ExecuteAsync(schema, $"""DELETE FROM "{schema}".audit_log;""");
            (await ReadCorrelationIdsAsync(schema)).Should().HaveCount(2, "the append-only guard is restored after chunked pruning");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task PruneAsync_UnboundedPolicy_RemovesNothing()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogRetentionPrunerTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = new PostgresAuditLog(Provider(schema), NullLogger<PostgresAuditLog>.Instance, schema);
            await sink.RecordAsync(Event("a") with { Timestamp = DateTimeOffset.UtcNow.AddYears(-5) });
            await sink.RecordAsync(Event("b") with { Timestamp = DateTimeOffset.UtcNow.AddYears(-5) });

            var pruner = new PostgresAuditLogRetentionPruner(
                Provider(schema), NullLogger<PostgresAuditLogRetentionPruner>.Instance, schema);

            var removed = await pruner.PruneAsync(
                new AuditRetentionPolicy { RetentionWindow = TimeSpan.Zero },
                CancellationToken.None);

            removed.Should().Be(0, "an unbounded policy retains forever");
            (await ReadCorrelationIdsAsync(schema)).Should().HaveCount(2);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task PruneAsync_AllRowsExpired_ClearsTable_AndRestoresAppendOnlyGuard()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogRetentionPrunerTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = new PostgresAuditLog(Provider(schema), NullLogger<PostgresAuditLog>.Instance, schema);
            await sink.RecordAsync(Event("a") with { Timestamp = DateTimeOffset.UtcNow.AddDays(-200) });
            await sink.RecordAsync(Event("b") with { Timestamp = DateTimeOffset.UtcNow.AddDays(-150) });

            var pruner = new PostgresAuditLogRetentionPruner(
                Provider(schema), NullLogger<PostgresAuditLogRetentionPruner>.Instance, schema);

            var removed = await pruner.PruneAsync(
                new AuditRetentionPolicy { RetentionWindow = TimeSpan.FromDays(90) },
                CancellationToken.None);

            removed.Should().Be(2);
            (await ReadCorrelationIdsAsync(schema)).Should().BeEmpty();

            // The append-only DELETE guard must be reinstated after the prune so a
            // subsequent ordinary delete is once again a no-op.
            await sink.RecordAsync(Event("c") with { Timestamp = DateTimeOffset.UtcNow });
            await ExecuteAsync(schema, $"""DELETE FROM "{schema}".audit_log;""");
            (await ReadCorrelationIdsAsync(schema)).Should().ContainSingle().Which.Should().Be("c");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task PruneAsync_TableLockedByConcurrentReader_TimesOutAndDefersGracefully()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogRetentionPrunerTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = new PostgresAuditLog(Provider(schema), NullLogger<PostgresAuditLog>.Instance, schema);
            await sink.RecordAsync(Event("old-locked") with { Timestamp = DateTimeOffset.UtcNow.AddDays(-120) });

            await using var heldLock = await HoldAuditLogReadLockAsync(schema);
            var pruner = CreateFastBackoffPruner(schema);
            var policy = new AuditRetentionPolicy { RetentionWindow = TimeSpan.FromDays(90) };
            var removed = await pruner.PruneAsync(policy, CancellationToken.None);
            removed.Should().Be(0, "pruner should back off and defer on 55P03 instead of stalling writes");

            await heldLock.ReleaseAsync();
            (await pruner.PruneAsync(policy, CancellationToken.None)).Should().Be(1);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task PruneAsync_AllRowsInitiallyExpired_ConcurrentBackdatedInsertDoesNotBreakChain()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresAuditLogRetentionPrunerTests));
        try
        {
            await EnsureAuditLogTableAsync(schema);
            var sink = KeyedSink(schema);
            var now = DateTimeOffset.UtcNow;

            await sink.RecordAsync(Event("expired-0") with { Timestamp = now.AddDays(-120) });
            await sink.RecordAsync(Event("expired-1") with { Timestamp = now.AddDays(-100) });

            await using var heldLock = await HoldAuditLogReadLockAsync(schema);
            var injected = false;
            var pruner = new PostgresAuditLogRetentionPruner(
                Provider(schema), NullLogger<PostgresAuditLogRetentionPruner>.Instance, schema)
            {
                LockOptions = new PostgresAuditLogRetentionPruner.LockBackoffOptions
                {
                    LockTimeout = TimeSpan.FromMilliseconds(150),
                    MaxRetries = 1,
                    BaseDelay = TimeSpan.FromMilliseconds(10),
                    DelayAsync = async (_, ct) =>
                    {
                        if (injected)
                        {
                            return;
                        }

                        injected = true;
                        await heldLock.ReleaseAsync();
                        // After ReadKeepFromAsync saw only expired rows, concurrent writes land:
                        // a retained row, a backdated expired row, and another retained row.
                        await sink.RecordAsync(Event("live-0") with { Timestamp = now.AddDays(-10) }, ct);
                        await sink.RecordAsync(Event("live-backdated") with { Timestamp = now.AddDays(-95) }, ct);
                        await sink.RecordAsync(Event("live-1") with { Timestamp = now.AddDays(-1) }, ct);
                    },
                },
            };

            var removed = await pruner.PruneAsync(
                new AuditRetentionPolicy { RetentionWindow = TimeSpan.FromDays(90) },
                CancellationToken.None);

            injected.Should().BeTrue("the simulated lock wait should inject concurrent writes before the delete runs");
            removed.Should().Be(2, "only the rows visible before the prune boundary may be removed");
            (await ReadCorrelationIdsAsync(schema)).Should().ContainInOrder("live-0", "live-backdated", "live-1");

            var report = await KeyedVerifier(schema).VerifyAsync();
            report.Verified.Should().BeTrue("concurrent backdated rows must not be deleted out of the live hash chain");
            report.RowsChecked.Should().Be(3);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private PostgresAuditLogRetentionPruner CreateFastBackoffPruner(string schema)
        => new(Provider(schema), NullLogger<PostgresAuditLogRetentionPruner>.Instance, schema)
        {
            LockOptions = new PostgresAuditLogRetentionPruner.LockBackoffOptions
            {
                LockTimeout = TimeSpan.FromMilliseconds(150),
                MaxRetries = 1,
                BaseDelay = TimeSpan.FromMilliseconds(25),
                DelayAsync = static (delay, ct) => Task.Delay(delay, ct),
            },
        };

    private async Task<HeldReadLock> HoldAuditLogReadLockAsync(string schema)
    {
        var conn = await fixture.GetConnectionAsync(schema);
        var tx = await conn.BeginTransactionAsync();
        await using var lockCmd = conn.CreateCommand();
        lockCmd.Transaction = tx;
        lockCmd.CommandText = $"""SELECT count(*) FROM "{schema}".audit_log;""";
        _ = await lockCmd.ExecuteScalarAsync();
        return new HeldReadLock(conn, tx);
    }

    private sealed class HeldReadLock(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        private bool _released;

        public async Task ReleaseAsync()
        {
            if (_released)
            {
                return;
            }

            _released = true;
            await transaction.RollbackAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private static readonly byte[] ChainKey = Enumerable.Repeat((byte)0x21, 32).ToArray();

    private PostgresAuditLog KeyedSink(string schema)
        => new(Provider(schema), NullLogger<PostgresAuditLog>.Instance, schema, ChainKey);

    private PostgresAuditLogIntegrityVerifier KeyedVerifier(string schema)
        => new(Provider(schema), schema, ChainKey);

    private static AuditEvent Event(string correlationId) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        EventType = AuditEventType.Authentication,
        Actor = "user-1",
        ActorType = AuditActorType.UserId,
        ResourceType = "http",
        ResourceId = "/api/v1/admin/x",
        Action = "auth.success",
        Outcome = AuditOutcome.Success,
        CorrelationId = correlationId,
        RemoteIp = "10.0.0.1",
        UserAgent = "agent/1.0",
        Details = "{}",
    };

    private TestConnectionProvider Provider(string schema) => new(fixture.DataSource, schema);

    private async Task<List<string>> ReadCorrelationIdsAsync(string schema)
    {
        await using var conn = await fixture.GetConnectionAsync(schema);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""SELECT correlation_id FROM "{schema}".audit_log ORDER BY audit_id ASC;""";
        await using var reader = await cmd.ExecuteReaderAsync();
        var results = new List<string>();
        while (await reader.ReadAsync())
        {
            results.Add(reader.GetString(0));
        }

        return results;
    }

    private async Task ExecuteAsync(string schema, string sql)
    {
        await using var conn = await fixture.GetConnectionAsync(schema);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task EnsureAuditLogTableAsync(string schema)
    {
        await fixture.ExecuteAsync($"""
            CREATE TABLE IF NOT EXISTS "{schema}".audit_log (
                {AuditLogTestTable.Columns}
                entry_hash       CHAR(64)
            );

            DROP RULE IF EXISTS audit_log_no_update ON "{schema}".audit_log;
            CREATE RULE audit_log_no_update AS ON UPDATE TO "{schema}".audit_log DO INSTEAD NOTHING;

            DROP RULE IF EXISTS audit_log_no_delete ON "{schema}".audit_log;
            CREATE RULE audit_log_no_delete AS ON DELETE TO "{schema}".audit_log DO INSTEAD NOTHING;
            """);
    }

    private sealed class TestConnectionProvider(NpgsqlDataSource dataSource, string schemaName) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => dataSource.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SET search_path TO \"{schemaName}\", public;";
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return conn;
        }

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var conn = await OpenConnectionAsync(cancellationToken);
            try
            {
                var tx = await conn.BeginTransactionAsync(isolationLevel, cancellationToken);
                return (conn, tx);
            }
            catch
            {
                await conn.DisposeAsync();
                throw;
            }
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => operation();
    }
}
