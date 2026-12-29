// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class SingleTransactionLayerPublishingTests
{
    private const string BlockedOnServices = """
        FROM pg_locks WHERE locktype = 'relation' AND relation = 'honua.services'::regclass AND NOT granted
        """;

    private static readonly TimeSpan WellAbandoned = PostgreSqlLayerPublishingService.AbandonedCopyAge * 2;

    [IntegrationTest]
    public async Task ReclaimAbandonedCopies_AfterAKilledPublish_RemovesRowsIndexAndRecord()
    {
        var (publisher, _) = CreatePublisher();
        var killedLayerId = await SeedCopiedRowsAsync(rowCount: 5);
        await RecordCopyAsync(killedLayerId, WellAbandoned, new() { GlobalIdField = "globalid" });
        await CreateGlobalIdIndexAsync(killedLayerId);

        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());

        (await CountFeatureRowsAsync(killedLayerId)).Should().Be(0);
        (await CountGlobalIdIndexesAsync(killedLayerId)).Should().Be(0);
        (await CountCopyRecordsAsync(killedLayerId)).Should().Be(0);
    }

    [IntegrationTest]
    public async Task ReclaimAbandonedCopies_RowsOfADeletedLayerWithoutARecord_AreLeftToTheirOwnCleanupJob()
    {
        var (publisher, _) = CreatePublisher();
        var deletedLayerId = await SeedCopiedRowsAsync(rowCount: 3);

        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());

        (await CountFeatureRowsAsync(deletedLayerId)).Should().Be(3);
    }

    [IntegrationTest]
    public async Task ReclaimAbandonedCopies_OneCopyCannotBeRemoved_RemovesTheOthersAndKeepsItsRecord()
    {
        var (publisher, _) = CreatePublisher();
        var blockedLayerId = await SeedCopiedRowsAsync(rowCount: 1);
        var otherLayerId = await SeedCopiedRowsAsync(rowCount: 1);
        await RecordCopyAsync(blockedLayerId, WellAbandoned * 2, new() { GlobalIdField = "globalid" });
        await RecordCopyAsync(otherLayerId, WellAbandoned);
        await CreateGlobalIdIndexAsync(blockedLayerId);

        await using (var reader = await fixture.DataSource.OpenConnectionAsync())
        await using (var readTransaction = await reader.BeginTransactionAsync())
        {
            await using var read = new NpgsqlCommand("SELECT 1 FROM honua.features LIMIT 1", reader, readTransaction);
            await read.ExecuteScalarAsync();

            await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());
        }

        (await CountCopyRecordsAsync(otherLayerId)).Should().Be(0);
        (await CountCopyRecordsAsync(blockedLayerId)).Should().Be(1, "a later pass must find the index it could not drop");

        await ExecuteForLayerAsync(
            "UPDATE honua.unpublished_layer_copies SET claimed_at = claimed_at - interval '1 day' WHERE layer_id = @layerId",
            blockedLayerId);
        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());

        (await CountCopyRecordsAsync(blockedLayerId)).Should().Be(0);
        (await CountGlobalIdIndexesAsync(blockedLayerId)).Should().Be(0);
    }

    [IntegrationTest]
    public async Task ReclaimAbandonedCopies_WhileAPublishWaitsForItsCatalogCommit_KeepsItsRows()
    {
        var (publisher, _) = CreatePublisher();
        await using var publish = await PublishHeldBeforeCatalogAsync(publisher);

        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());

        (await CountFeatureRowsAsync(publish.LayerId)).Should().Be(2);
        await publish.ReleaseAsync();
        var published = await publish.Completion;
        published.StorageLayerId.Should().Be(publish.LayerId);
        (await CountFeatureRowsAsync(publish.LayerId)).Should().Be(2);
        (await CountCopyRecordsAsync(publish.LayerId)).Should().Be(0, "the published layer now owns the rows");
    }

    [IntegrationTest]
    public async Task ReclaimAbandonedCopies_PublishStillConnectedAfterTheMinimumAge_KeepsItsRows()
    {
        var (publisher, _) = CreatePublisher();
        await using var publish = await PublishHeldBeforeCatalogAsync(publisher);
        await AgeRecordAsync(publish.LayerId);

        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());

        (await CountCopyRecordsAsync(publish.LayerId)).Should().Be(1);
        await publish.ReleaseAsync();
        (await publish.Completion).StorageLayerId.Should().Be(publish.LayerId);
        (await CountFeatureRowsAsync(publish.LayerId)).Should().Be(2);
    }

    [IntegrationTest]
    public async Task PublishLayerAsync_ItsCopyWasClaimedBeforeTheCatalogCommit_FailsAndPublishesNoLayer()
    {
        var (publisher, _) = CreatePublisher();
        await using var publish = await PublishHeldBeforeCatalogAsync(publisher);
        await ExecuteForLayerAsync(
            "UPDATE honua.unpublished_layer_copies SET claimed_at = clock_timestamp() WHERE layer_id = @layerId",
            publish.LayerId);

        await publish.ReleaseAsync();

        var completion = () => publish.Completion;
        (await completion.Should().ThrowAsync<LayerPublishingException>())
            .Which.ErrorKind.Should().Be(LayerPublishingErrorKind.Conflict);
        (await CountLayersAsync(publish.LayerId)).Should().Be(0);
        (await CountFeatureRowsAsync(publish.LayerId)).Should().Be(0);
    }

    [IntegrationTest]
    public async Task PublishLayerAsync_ItsDatabaseSessionEndedBeforeTheCatalogCommit_PublishesNoLayerAndLeavesNoRows()
    {
        var (publisher, _) = CreatePublisher();
        await using var publish = await PublishHeldBeforeCatalogAsync(publisher);
        await AgeRecordAsync(publish.LayerId);

        (await ReadScalarLongAsync($"SELECT COUNT(pg_terminate_backend(pid)) {BlockedOnServices}", _ => { })).Should().Be(1);
        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());

        var completion = () => publish.Completion;
        await completion.Should().ThrowAsync<Exception>();
        await publish.ReleaseAsync();
        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());
        (await CountLayersAsync(publish.LayerId)).Should().Be(0);
        (await CountFeatureRowsAsync(publish.LayerId)).Should().Be(0);
        (await CountCopyRecordsAsync(publish.LayerId)).Should().Be(0);
    }

    [IntegrationTest]
    public async Task ReclaimAbandonedCopies_AfterARetryOfTheKilledPublishSucceeded_RemovesOnlyTheKilledAttempt()
    {
        var (publisher, _) = CreatePublisher();
        var killedLayerId = await SeedCopiedRowsAsync(rowCount: 2);
        await RecordCopyAsync(killedLayerId, WellAbandoned);
        var retried = await publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest());

        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());

        retried.StorageLayerId.Should().NotBe(killedLayerId);
        (await CountFeatureRowsAsync(killedLayerId)).Should().Be(0);
        (await CountFeatureRowsAsync(retried.StorageLayerId)).Should().Be(2);
    }

    [IntegrationTheory]
    [InlineData(0, 3)]
    [InlineData(24, 0)]
    public async Task ReclaimAbandonedCopies_CopyClaimedByAnotherServer_IsTakenOverOnlyOnceThatServerStopped(
        int hoursSinceClaim, int expectedRows)
    {
        var (publisher, _) = CreatePublisher();
        var layerId = await SeedCopiedRowsAsync(rowCount: 3);
        await RecordCopyAsync(layerId, WellAbandoned);
        await ExecuteForLayerAsync(
            $"UPDATE honua.unpublished_layer_copies SET claimed_at = now() - interval '{hoursSinceClaim} hours' WHERE layer_id = @layerId",
            layerId);

        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());

        (await CountFeatureRowsAsync(layerId)).Should().Be(expectedRows);
    }

    [IntegrationTest]
    public async Task ReclaimAbandonedCopies_FeaturesTableIsGone_RemovesTheRecord()
    {
        var (publisher, _) = CreatePublisher();
        var layerId = NewSeededLayerId();
        await RecordCopyAsync(layerId, WellAbandoned, new() { FeaturesSchema = "dropped_schema" });

        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());

        (await CountCopyRecordsAsync(layerId)).Should().Be(0);
    }

    [IntegrationTest]
    public async Task ReclaimAbandonedCopies_FamilyViewNamedByTwoCopies_StaysUntilTheLastOneIsRemoved()
    {
        var (publisher, _) = CreatePublisher();
        const string view = "parcels_abandoned_points";
        var abandonedLayerId = await SeedCopiedRowsAsync(rowCount: 1);
        var retriedLayerId = await SeedCopiedRowsAsync(rowCount: 1);
        await ExecuteForLayerAsync($"CREATE VIEW \"{_schema}\".{view} AS SELECT 1 AS id", abandonedLayerId);
        await RecordCopyAsync(abandonedLayerId, WellAbandoned);
        await RecordCopyAsync(retriedLayerId, TimeSpan.Zero);
        foreach (var layerId in new[] { abandonedLayerId, retriedLayerId })
        {
            await ExecuteForLayerAsync(
                $"UPDATE honua.unpublished_layer_copies SET view_schema = '{_schema}', view_name = '{view}' WHERE layer_id = @layerId", layerId);
        }

        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());
        (await CountCopyRecordsAsync(abandonedLayerId)).Should().Be(0);
        (await CountViewsAsync(view)).Should().Be(1);

        await AgeRecordAsync(retriedLayerId);
        await publisher.ReclaimAbandonedCopiesAsync(ConnectionString());
        (await CountViewsAsync(view)).Should().Be(0);
    }

    private Task AgeRecordAsync(int layerId)
        => ExecuteForLayerAsync(
            "UPDATE honua.unpublished_layer_copies SET copied_at = copied_at - interval '1 day' WHERE layer_id = @layerId", layerId);

    private Task<long> CountViewsAsync(string view)
        => ReadScalarLongAsync(
            "SELECT COUNT(*) FROM pg_catalog.pg_views WHERE schemaname = @schema AND viewname = @view",
            command =>
            {
                command.Parameters.AddWithValue("schema", _schema);
                command.Parameters.AddWithValue("view", view);
            });

    private Task<long> CountLayersAsync(int layerId)
        => ReadScalarLongAsync(
            "SELECT COUNT(*) FROM honua.layers WHERE layer_id = @layerId",
            command => command.Parameters.AddWithValue("layerId", layerId));

    // The lock lets the publish copy and commit its rows, then stops its catalog transaction at the service row.
    private async Task<HeldPublish> PublishHeldBeforeCatalogAsync(PostgreSqlLayerPublishingService publisher)
    {
        var lastRecordedId = await ReadScalarLongAsync(
            "SELECT COALESCE(MAX(layer_id), 0) FROM honua.layers", _ => { });
        var connection = await fixture.DataSource.OpenConnectionAsync();
        var transaction = await connection.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("LOCK TABLE honua.services IN SHARE MODE", connection, transaction))
        {
            await hold.ExecuteNonQueryAsync();
        }

        var completion = publisher.PublishLayerAsync(ConnectionString(), ParcelsRequest());
        var layerId = 0L;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!completion.IsCompleted && (layerId == 0 || await ReadScalarLongAsync($"SELECT COUNT(*) {BlockedOnServices}", _ => { }) == 0))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), limit.Token);
            layerId = await ReadScalarLongAsync(
                "SELECT COALESCE(MAX(layer_id), 0) FROM honua.unpublished_layer_copies WHERE layer_id > @last AND claimed_at IS NULL",
                command => command.Parameters.AddWithValue("last", lastRecordedId));
        }

        completion.IsCompleted.Should().BeFalse("the publish must still wait for its catalog transaction");
        return new HeldPublish(transaction, completion, (int)layerId);
    }

    private int NewSeededLayerId()
    {
        var layerId = Random.Shared.Next(600_000_000, 950_000_000);
        _seededLayerIds.Add(layerId);
        return layerId;
    }

    private async Task<int> SeedCopiedRowsAsync(int rowCount)
    {
        var layerId = NewSeededLayerId();
        await ExecuteForLayerAsync($"""
            INSERT INTO honua.features (layer_id, geometry, attributes)
            SELECT @layerId, ST_SetSRID(ST_MakePoint(-157.85, 21.30), 4326), jsonb_build_object('globalid', gen_random_uuid()::text)
            FROM generate_series(1, {rowCount});
            """, layerId);
        return layerId;
    }

    private sealed record CopyStorage
    {
        public string? GlobalIdField { get; init; }

        public string FeaturesSchema { get; init; } = "honua";
    }

    private Task RecordCopyAsync(int layerId, TimeSpan age, CopyStorage? storage = null)
    {
        storage ??= new();
        return ExecuteForLayerAsync($"""
            INSERT INTO honua.unpublished_layer_copies (layer_id, features_schema, global_id_field, copied_at)
            VALUES (@layerId, '{storage.FeaturesSchema}', {(storage.GlobalIdField is null ? "NULL" : $"'{storage.GlobalIdField}'")}, now() - interval '{age.TotalSeconds} seconds');
            """, layerId);
    }

    private Task CreateGlobalIdIndexAsync(int layerId)
        => ExecuteForLayerAsync($"""
            DO $$ BEGIN EXECUTE format(
                'CREATE UNIQUE INDEX %I ON honua.features ((NULLIF(attributes->>''globalid'', '''')::uuid)) WHERE layer_id = {layerId}',
                'idx_features_gid_' || md5('{layerId}:globalid')); END $$;
            """, layerId);

    private Task<long> CountGlobalIdIndexesAsync(int layerId)
        => ReadScalarLongAsync(
            "SELECT COUNT(*) FROM pg_catalog.pg_class WHERE relname = 'idx_features_gid_' || md5(@layerId::text || ':globalid')",
            command => command.Parameters.AddWithValue("layerId", layerId));

    private Task<long> CountCopyRecordsAsync(int layerId)
        => ReadScalarLongAsync(
            "SELECT COUNT(*) FROM honua.unpublished_layer_copies WHERE layer_id = @layerId",
            command => command.Parameters.AddWithValue("layerId", layerId));

    private async Task ExecuteForLayerAsync(string sql, int layerId)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        if (sql.Contains("@layerId", StringComparison.Ordinal))
        {
            command.Parameters.AddWithValue("layerId", layerId);
        }

        await command.ExecuteNonQueryAsync();
    }

    private sealed class HeldPublish(
        NpgsqlTransaction hold, Task<PublishedLayerSummary> completion, int layerId) : IAsyncDisposable
    {
        private readonly NpgsqlConnection _connection = hold.Connection!;

        public Task<PublishedLayerSummary> Completion => completion;

        public int LayerId => layerId;

        public Task ReleaseAsync() => hold.RollbackAsync();

        public async ValueTask DisposeAsync()
        {
            await hold.DisposeAsync();
            await _connection.DisposeAsync();
            await completion.ContinueWith(static _ => { }, TaskScheduler.Default);
        }
    }
}
