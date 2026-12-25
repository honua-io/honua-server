// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Server.Tests.Features.FeatureStore;

public sealed partial class BranchVersioningIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task Reconcile_DefaultChangesARowBeforeItsMerge_ReportsTheRowAndKeepsTheMergeBase()
    {
        var store = CreateFeatureStore();
        long[] rows = [await CreateOpenFeatureAsync(store, 31), await CreateOpenFeatureAsync(store, 32)];
        var version = await CreateVersionManager().CreateAsync(
            new CreateVersionRequest("ChangedBeforeMerge", "sde", VersionAccess.Public), CancellationToken.None);
        await RenameInVersionAsync(store, version, rows);
        await SetDefaultStatusAsync("closed", rows);

        await using (await ReopenTheOtherRowOnFirstMergeAsync(version, rows))
        {
            var raced = await CreateVersionManager().ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);

            raced.CanPost.Should().BeFalse();
            raced.NewCommonAncestorGeneration.Should().Be(version.CommonAncestorGeneration);
            raced.Conflicts.Should().ContainSingle().Which.DefaultAttributesJson.Should().Contain("reopened");
        }

        (await CreateVersionManager().ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None))
            .CanPost.Should().BeTrue();
        (await CreateVersionManager().PostAsync(version.VersionId, CancellationToken.None)).Posted.Should().BeTrue();
        var stored = await store.QueryAsync(PointsLayerId, new FeatureQuery(), CancellationToken.None);
        var posted = stored.Items.Where(item => rows.Contains(item.Id)).ToArray();
        posted.Select(NameOf).Should().Equal("Branch", "Branch");
        posted.Select(item => FieldValue(item, "status")).Should().BeEquivalentTo("closed", "reopened");
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task Post_DefaultDeletedTheRowAfterReconcile_RecordsAnUpdateDeleteConflict()
    {
        var store = CreateFeatureStore();
        var row = await CreateOpenFeatureAsync(store, 33);
        var version = await ReconciledVersionAsync(store, "DeletedAfterReconcile", row);

        await store.ApplyEditsAsync(PointsLayerId, FeatureEditBatch.Create(deletes: [row]), CancellationToken.None);

        (await PendingAfterBlockedPostAsync(version)).ConflictType.Should().Be(ReplicaConflictType.UpdateDelete);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    public async Task Post_DefaultChangedTheSameFieldAfterReconcile_RecordsTheFieldDifference()
    {
        var store = CreateFeatureStore();
        var row = await CreateOpenFeatureAsync(store, 34);
        var version = await ReconciledVersionAsync(store, "ChangedAfterReconcile", row);

        await SetDefaultNameAsync(row, "Default");

        var conflict = await PendingAfterBlockedPostAsync(version);
        conflict.ConflictType.Should().Be(ReplicaConflictType.Attribute);
        var difference = conflict.FieldDiffs.Should().ContainSingle().Subject;
        difference.Name.Should().Be("name");
        difference.Default.Should().Contain("Default");
        difference.Version.Should().Contain("Branch");
    }

    private static async Task<long> CreateOpenFeatureAsync(PostgresFeatureStoreRefactored store, double position)
        => (await store.CreateAsync(
            PointsLayerId,
            BuildFeatureWithFields(position, position, ("name", "Original"), ("status", "open")),
            CancellationToken.None)).Id;

    private static async Task RenameInVersionAsync(
        PostgresFeatureStoreRefactored store, GdbVersion version, params long[] rows)
    {
        var current = await store.QueryAsync(PointsLayerId, new FeatureQuery(), CancellationToken.None);
        await store.ApplyEditsAsync(
            PointsLayerId,
            FeatureEditBatch.Create(
                updates: [.. current.Items.Where(item => rows.Contains(item.Id))
                    .Select(item => item with { Attributes = item.Attributes.SetItem("name", "Branch") })],
                versionContext: VersionContext.ForVersion(version)),
            CancellationToken.None);
    }

    private async Task<GdbVersion> ReconciledVersionAsync(PostgresFeatureStoreRefactored store, string name, long row)
    {
        var version = await CreateVersionManager().CreateAsync(
            new CreateVersionRequest(name, "sde", VersionAccess.Public), CancellationToken.None);
        await RenameInVersionAsync(store, version, row);
        var reconciled = await CreateVersionManager().ReconcileAsync(version.VersionId, cancellationToken: CancellationToken.None);
        reconciled.CanPost.Should().BeTrue();
        return version;
    }

    private async Task<VersionReconcileConflict> PendingAfterBlockedPostAsync(GdbVersion version)
    {
        (await CreateVersionManager().PostAsync(version.VersionId, CancellationToken.None)).BlockedByConflicts.Should().BeTrue();
        var pending = await CreateVersionManager().GetPendingConflictsAsync(version.VersionId, cancellationToken: CancellationToken.None);
        return pending.Should().ContainSingle().Subject;
    }

    private async Task SetDefaultStatusAsync(string status, long[] rows)
    {
        await using var connection = await OpenSchemaConnectionAsync();
        await using var update = new NpgsqlCommand("""
            UPDATE features SET attributes = jsonb_set(attributes, '{status}', to_jsonb(@status::text))
            WHERE layer_id = @layer AND objectid = ANY(@rows)
            """, connection);
        update.Parameters.AddWithValue("status", status);
        update.Parameters.AddWithValue("layer", PointsLayerId);
        update.Parameters.AddWithValue("rows", rows);
        (await update.ExecuteNonQueryAsync()).Should().Be(rows.Length);
    }

    // The merge of either row changes the other row in DEFAULT, so the second merge always meets a newer row.
    private async Task<OverlayTrigger> ReopenTheOtherRowOnFirstMergeAsync(GdbVersion version, long[] rows)
    {
        var name = $"{_schema}_reopen";
        var connection = await OpenSchemaConnectionAsync();
        await using var create = new NpgsqlCommand($"""
            CREATE FUNCTION {_schema}.reopen_other_row() RETURNS TRIGGER AS $$
            BEGIN
                UPDATE {_schema}.features SET attributes = jsonb_set(attributes, '{"{status}"}', '"reopened"')
                WHERE layer_id = {PointsLayerId} AND objectid IN ({rows[0]}, {rows[1]}) AND objectid <> NEW.objectid;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER {name} AFTER UPDATE ON honua.version_edits
                FOR EACH ROW WHEN (NEW.version_id = '{version.VersionId}') EXECUTE FUNCTION {_schema}.reopen_other_row();
            """, connection);
        await create.ExecuteNonQueryAsync();
        return new OverlayTrigger(connection, name);
    }

    private sealed class OverlayTrigger(NpgsqlConnection connection, string name) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await using (var drop = new NpgsqlCommand($"DROP TRIGGER {name} ON honua.version_edits", connection))
            {
                await drop.ExecuteNonQueryAsync();
            }

            await connection.DisposeAsync();
        }
    }
}
