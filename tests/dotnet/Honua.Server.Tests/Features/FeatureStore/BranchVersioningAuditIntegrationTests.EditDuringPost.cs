// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Server.Tests.Features.FeatureStore;

public sealed partial class BranchVersioningAuditIntegrationTests
{
    private static readonly TimeSpan BlockedSessionTimeout = TimeSpan.FromSeconds(30);

    [IntegrationTest]
    public async Task Post_WhenBranchCreateArrivesDuringReplay_KeepsTheCreatedFeature()
    {
        var store = CreateFeatureStore();
        var version = await CreatePublicVersionAsync(CreateVersionManager());
        await CreateBranchFeatureAsync(version, "Posted");

        var edit = await ApplyEditDuringReplayAsync(
            version,
            FeatureEditBatch.Create(
                creates: [BuildFeature("Created during post", (2, 2))],
                versionContext: VersionContext.ForVersion(version)));

        edit.CreatedCount.Should().Be(1);
        (await ReadVersionNamesAsync(store, version)).Should().BeEquivalentTo("Posted", "Created during post");
    }

    [IntegrationTest]
    public async Task Post_WhenBranchCreatedRowIsUpdatedDuringReplay_KeepsTheUpdate()
    {
        var store = CreateFeatureStore();
        var version = await CreatePublicVersionAsync(CreateVersionManager());
        var objectId = await CreateBranchFeatureAsync(version, "Posted");

        var edit = await ApplyEditDuringReplayAsync(
            version,
            FeatureEditBatch.Create(
                updates: [BuildFeature("Updated during post", (2, 2), objectId)],
                versionContext: VersionContext.ForVersion(version)));

        edit.UpdatedCount.Should().Be(1);
        (await ReadVersionNamesAsync(store, version)).Should().BeEquivalentTo("Updated during post");
    }

    [IntegrationTest]
    public async Task Post_WhenSeveralBranchCreatedRowsAreUpdatedDuringReplay_KeepsEveryUpdate()
    {
        var store = CreateFeatureStore();
        var version = await CreatePublicVersionAsync(CreateVersionManager());
        var first = await CreateBranchFeatureAsync(version, "Posted first");
        var second = await CreateBranchFeatureAsync(version, "Posted second");

        var edit = await ApplyEditDuringReplayAsync(
            version,
            FeatureEditBatch.Create(
                updates: [BuildFeature("First updated during post", (2, 2), first), BuildFeature("Second updated during post", (3, 3), second)],
                versionContext: VersionContext.ForVersion(version)));

        edit.UpdatedCount.Should().Be(2);
        (await ReadVersionNamesAsync(store, version)).Should().BeEquivalentTo("First updated during post", "Second updated during post");
    }

    [IntegrationTest]
    public async Task ApplyEdits_WhenPostVersionRowUpdatesCascadeAcrossRetries_KeepsEveryUpdate()
    {
        var store = CreateFeatureStore();
        var version = await CreatePublicVersionAsync(CreateVersionManager());
        var first = await CreateBranchFeatureAsync(version, "Posted first");
        var second = await CreateBranchFeatureAsync(version, "Posted second");

        var edit = await ApplyEditAcrossVersionRowUpdatesAsync(
            version,
            FeatureEditBatch.Create(
                updates: [BuildFeature("First updated after cascade", (2, 2), first), BuildFeature("Second updated after cascade", (3, 3), second)],
                versionContext: VersionContext.ForVersion(version)),
            updateCount: 4);

        edit.UpdatedCount.Should().Be(2);
        (await ReadVersionNamesAsync(store, version)).Should().BeEquivalentTo("First updated after cascade", "Second updated after cascade");
    }

    private async Task<long> CreateBranchFeatureAsync(GdbVersion version, string name)
    {
        var created = await CreateFeatureStore().ApplyEditsAsync(
            PointsLayerId,
            FeatureEditBatch.Create(creates: [BuildFeature(name, (1, 1))], versionContext: VersionContext.ForVersion(version)),
            CancellationToken.None);
        return created.CreatedIds.Single();
    }

    private static async Task<IEnumerable<string>> ReadVersionNamesAsync(
        PostgresFeatureStoreRefactored store, GdbVersion version)
    {
        var rows = await store.QueryAsync(
            PointsLayerId,
            new FeatureQuery { VersionContext = VersionContext.ForVersion(version) },
            CancellationToken.None);
        return rows.Items.Select(NameOf);
    }

    // Pauses the post inside its replay INSERT, after that statement has read the overlay, and submits the
    // edit there. The edit then either commits at once or waits for the post.
    private async Task<FeatureEditResult> ApplyEditDuringReplayAsync(GdbVersion version, FeatureEditBatch edit)
    {
        var lockKey = Random.Shared.NextInt64(1, long.MaxValue);
        await using var gate = await OpenSchemaConnectionAsync();
        var gatePid = gate.ProcessID;
        await ExecuteAsync(gate, $"""
            CREATE FUNCTION {_schema}.wait_for_replay_gate() RETURNS TRIGGER AS $$
            BEGIN
                PERFORM pg_advisory_xact_lock({lockKey});
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER wait_for_replay_gate BEFORE INSERT ON {_schema}.features
                FOR EACH ROW EXECUTE FUNCTION {_schema}.wait_for_replay_gate();
            SELECT pg_advisory_lock({lockKey});
            """);

        var post = CreateVersionManager().PostAsync(version.VersionId, CancellationToken.None);
        await WaitForBlockedSessionsAsync(gatePid, 1, post);
        var pendingEdit = CreateFeatureStore().ApplyEditsAsync(PointsLayerId, edit, CancellationToken.None);
        await WaitForBlockedSessionsAsync(gatePid, 2, pendingEdit);
        await ExecuteAsync(gate, $"SELECT pg_advisory_unlock({lockKey})");

        (await post).Posted.Should().BeTrue();
        return await pendingEdit;
    }

    // Count only sessions blocked directly or transitively on this test's gate connection so
    // unrelated concurrent tests cannot satisfy the barrier and release the lock early.
    private async Task WaitForBlockedSessionsAsync(int gatePid, int expected, Task unlessCompleted)
    {
        await using var connection = await OpenSchemaConnectionAsync();
        await using var command = new NpgsqlCommand("""
            WITH RECURSIVE blocked(pid) AS (
                SELECT pid FROM pg_stat_activity
                WHERE datname = current_database() AND @gatePid = ANY(pg_blocking_pids(pid))
                UNION
                SELECT a.pid FROM pg_stat_activity a
                JOIN blocked b ON b.pid = ANY(pg_blocking_pids(a.pid))
                WHERE a.datname = current_database()
            )
            SELECT count(*) FROM blocked
            """, connection);
        command.Parameters.AddWithValue("gatePid", gatePid);
        using var timeout = new CancellationTokenSource(BlockedSessionTimeout);
        while (!unlessCompleted.IsCompleted && (long)(await command.ExecuteScalarAsync(timeout.Token))! < expected)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    // Reproduces the 4 separate honua.gdb_versions commits a single PostAsync can emit
    // (Posting, replay guard, common_ancestor_gen, Active) while a RepeatableRead edit retries.
    private async Task<FeatureEditResult> ApplyEditAcrossVersionRowUpdatesAsync(
        GdbVersion version, FeatureEditBatch edit, int updateCount)
    {
        var (currentConn, currentTx) = await OpenVersionRowUpdateLockAsync(version.VersionId);
        try
        {
            var pendingEdit = CreateFeatureStore().ApplyEditsAsync(PointsLayerId, edit, CancellationToken.None);
            for (var step = 1; step < updateCount; step++)
            {
                await WaitForBlockedSessionsAsync(currentConn.ProcessID, 1, pendingEdit);
                var nextConn = await OpenSchemaConnectionAsync();
                var nextTx = await nextConn.BeginTransactionAsync();
                var nextUpdate = StartVersionRowUpdateAsync(nextConn, nextTx, version.VersionId);
                await WaitForBlockedSessionsAsync(currentConn.ProcessID, 2, pendingEdit);
                await currentTx.CommitAsync();
                await currentTx.DisposeAsync();
                await currentConn.DisposeAsync();
                (currentConn, currentTx) = (nextConn, nextTx);
                await nextUpdate;
            }

            await WaitForBlockedSessionsAsync(currentConn.ProcessID, 1, pendingEdit);
            await currentTx.CommitAsync();
            return await pendingEdit;
        }
        finally
        {
            await currentTx.DisposeAsync();
            await currentConn.DisposeAsync();
        }
    }

    private async Task<(NpgsqlConnection Connection, NpgsqlTransaction Transaction)> OpenVersionRowUpdateLockAsync(Guid versionId)
    {
        var connection = await OpenSchemaConnectionAsync();
        var transaction = await connection.BeginTransactionAsync();
        await StartVersionRowUpdateAsync(connection, transaction, versionId);
        return (connection, transaction);
    }

    private static async Task StartVersionRowUpdateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid versionId)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE honua.gdb_versions SET modified_at = now() WHERE version_id = $1",
            connection,
            transaction);
        command.Parameters.AddWithValue(versionId);
        await command.ExecuteNonQueryAsync();
    }
}
