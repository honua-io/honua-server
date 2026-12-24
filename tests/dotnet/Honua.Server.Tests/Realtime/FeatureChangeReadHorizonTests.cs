// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Infrastructure.Abstractions;
using Honua.Server.Features.ControlPlane;
using Honua.Server.Features.Realtime;
using Honua.Server.Features.Streaming;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Tests.Realtime;

// Change-feed readers take their committed horizon from honua.feature_change_read_horizon(). A
// later release replaces only that function body, so these tests replace it in their own migrated
// database (never the shared one) and check that the running readers follow it.
[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class FeatureChangeReadHorizonTests(FeatureChangeDatabaseFixture database)
    : IClassFixture<FeatureChangeDatabaseFixture>
{
    // Migration 241's body: the published committed prefix.
    private const string MigratedBody = """
        CREATE OR REPLACE FUNCTION honua.feature_change_read_horizon()
        RETURNS BIGINT LANGUAGE sql STABLE
        AS $$ SELECT published FROM honua.feature_change_prefix WHERE singleton $$;
        """;

    [IntegrationTest(Timeout = 120000)]
    public async Task ReadHorizon_AsMigrated_IsThePublishedCommittedPrefix()
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, 734301);
        await layer.InsertAsync("""{"name":"horizon"}""");
        var head = await layer.HeadAsync();

        (await ReadHorizonAsync()).Should().Be(head);
        (await CreateTracker().GetCurrentGenerationAsync()).Should().Be(head);
    }

    [IntegrationTest(Timeout = 120000)]
    public async Task ReadHorizon_ReplacedBody_IsWhatCursorReadersUse()
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, 734302);
        var before = await layer.HeadAsync();
        await layer.InsertAsync("""{"name":"published"}""");
        var published = await layer.HeadAsync();
        await layer.InsertAsync("""{"name":"not yet published"}""");
        (await layer.HeadAsync()).Should().BeGreaterThan(published);

        await PinHorizonAsync(published);
        try
        {
            (await CreateTracker().GetCurrentGenerationAsync()).Should().Be(published);

            var replicas = new PostgresReplicaRepository(Connections());
            var replica = await RegisterReplicaAsync(replicas, layer.LayerId);
            replica.LastSyncGeneration.Should().Be(published);
            (await replicas.GetAsync(replica.ReplicaId))!.Value.LastSyncGeneration.Should().Be(published);

            var version = await new PostgresVersionManager(Connections()).CreateAsync(
                new CreateVersionRequest($"horizon_{Guid.NewGuid():N}", "sde", VersionAccess.Public));
            version.CommonAncestorGeneration.Should().Be(published);
            version.BranchGeneration.Should().Be(published);

            var log = CreateLog();
            (await log.ReadHeadAsync(CancellationToken.None)).Should().Be(published);
            var changes = await log.ReadAsync(
                new FeatureChangeLogQuery(before, null, null, [layer.LayerId], 10), CancellationToken.None);
            changes.Select(change => change.Cursor).Should().Equal(published);
        }
        finally
        {
            await ExecuteAsync(MigratedBody);
        }
    }

    [IntegrationTest(Timeout = 120000)]
    public async Task ReadWindow_HorizonBelowNewestChanges_CountsOnlyPublishedChanges()
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, 734303);
        await layer.InsertAsync("""{"name":"first"}""");
        var first = await layer.HeadAsync();
        await layer.InsertAsync("""{"name":"second"}""");
        var published = await layer.HeadAsync();
        await InsertUnpublishedAsync(layer, 3);

        await PinHorizonAsync(published);
        try
        {
            var log = CreateLog(new RealtimeOptions { ResumeMaxEvents = 2 }, TimeProvider.System);
            var window = await log.ReadWindowAsync(CancellationToken.None);
            var cached = await log.ReadWindowAsync(CancellationToken.None);

            window.Head.Should().Be(published);
            window.Oldest.Should().BeLessThanOrEqualTo(first, "the two newest published changes stay resumable");
            cached.Should().Be(window);
        }
        finally
        {
            await ExecuteAsync(MigratedBody);
        }
    }

    [IntegrationTest(Timeout = 120000)]
    public async Task ReadWindow_HorizonBelowNewestChanges_AgesOutOnlyPublishedChanges()
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, 734304);
        await layer.InsertAsync("""{"name":"published"}""");
        var published = await layer.HeadAsync();
        await InsertUnpublishedAsync(layer, 2);

        await PinHorizonAsync(published);
        try
        {
            var afterRetention = new FixedTimeProvider(DateTimeOffset.UtcNow.AddDays(30));
            var window = await CreateLog(new RealtimeOptions(), afterRetention).ReadWindowAsync(CancellationToken.None);

            window.Head.Should().Be(published);
            window.Oldest.Should().Be(published + 1);
        }
        finally
        {
            await ExecuteAsync(MigratedBody);
        }
    }

    [IntegrationTest(Timeout = 120000)]
    public async Task ReadHorizon_OpenWriter_DoesNotPublishUntilCommit()
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, 734305);
        await layer.InsertAsync("""{"name":"committed"}""");
        var committed = await layer.HeadAsync();
        (await ReadHorizonAsync()).Should().Be(committed);
        await using var connection = await database.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var insert = new NpgsqlCommand("""
            INSERT INTO honua.features (layer_id, attributes)
            VALUES (@layer, '{"name":"in flight"}'::jsonb)
            RETURNING objectid
            """, connection, transaction);
        insert.Parameters.AddWithValue("layer", layer.LayerId);
        var objectId = (long)(await insert.ExecuteScalarAsync())!;

        (await ReadHorizonAsync()).Should().Be(committed);
        (await CreateLog().ReadAsync(
            new FeatureChangeLogQuery(committed, null, null, [layer.LayerId], 10), CancellationToken.None))
            .Should().BeEmpty();

        await transaction.CommitAsync();
        var published = await ReadHorizonAsync();
        published.Should().BeGreaterThan(committed);
        var resumed = await CreateLog().ReadAsync(
            new FeatureChangeLogQuery(committed, null, null, [layer.LayerId], 10), CancellationToken.None);
        var change = resumed.Should().ContainSingle().Which;
        change.ObjectId.Should().Be(objectId);
        change.Cursor.Should().Be(published);
    }

    [IntegrationTest(Timeout = 120000)]
    public async Task ReadHorizon_RolledBackAllocation_PublishesTheGapWithoutLosingLaterChanges()
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, 734306);
        await layer.InsertAsync("""{"name":"committed"}""");
        var committed = await layer.HeadAsync();
        await using var connection = await database.DataSource.OpenConnectionAsync();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO honua.features (layer_id, attributes)
                VALUES (@layer, '{"name":"rolled back"}'::jsonb)
                """, connection, transaction);
            insert.Parameters.AddWithValue("layer", layer.LayerId);
            await insert.ExecuteNonQueryAsync();
            await transaction.RollbackAsync();
        }

        await using var sequence = new NpgsqlCommand("SELECT last_value FROM honua.sync_generation", connection);
        var rolledBack = (long)(await sequence.ExecuteScalarAsync())!;
        rolledBack.Should().BeGreaterThan(committed);
        (await ReadHorizonAsync()).Should().Be(rolledBack, "a rolled-back allocation is a harmless gap");
        (await CreateTracker().GetCurrentGenerationAsync()).Should().Be(rolledBack);
        (await CreateLog().ReadAsync(
            new FeatureChangeLogQuery(committed, null, null, [layer.LayerId], 10), CancellationToken.None))
            .Should().BeEmpty();

        var objectId = await layer.InsertAsync("""{"name":"after rollback"}""");
        var resumed = await CreateLog().ReadAsync(
            new FeatureChangeLogQuery(committed, null, null, [layer.LayerId], 10), CancellationToken.None);
        resumed.Should().ContainSingle().Which.ObjectId.Should().Be(objectId);
    }

    [IntegrationTest(Timeout = 120000)]
    public async Task FeatureChangeCompactor_WithReplicasAndRetentionFloor_CompactsBehindOldestCursorAndPreservesLiveBaselines()
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, 734307);
        var replicas = new PostgresReplicaRepository(Connections());
        var replicaLowId = $"compact-low-{Guid.NewGuid():N}";
        var replicaHighId = $"compact-high-{Guid.NewGuid():N}";
        var oldTime = DateTimeOffset.UtcNow.AddDays(-120);
        var now = DateTimeOffset.UtcNow.AddDays(120);

        await ExecuteAsync("DELETE FROM honua.replicas; DELETE FROM honua.gdb_versions; UPDATE honua.feature_change_prefix SET compacted_through = 0 WHERE singleton;");
        try
        {
            var seeded = await SeedCompactionHistoryAsync(layer, oldTime);
            await UpsertCompactionReplicaAsync(replicas, new CompactionReplicaSeed { ReplicaId = replicaLowId, LayerId = layer.LayerId, Timestamp = oldTime, Cursor = seeded.LowCursor });
            await UpsertCompactionReplicaAsync(replicas, new CompactionReplicaSeed { ReplicaId = replicaHighId, LayerId = layer.LayerId, Timestamp = oldTime, Cursor = seeded.HighCursor });

            var sweeper = CreateCompactionSweeper(TimeSpan.FromDays(90), now);
            (await sweeper.SweepAsync(CancellationToken.None))
                .Should().BeGreaterThanOrEqualTo(3, "superseded live insert and deleted object rows at or below lowCursor are removed");

            await AssertCompactedReplicaWindowAsync(layer.LayerId, seeded);

            await replicas.RemoveAsync(replicaLowId);
            await replicas.RemoveAsync(replicaHighId);
            (await CreateCompactor(featureChangeHistory: null, now).CompactOnceAsync(100, CancellationToken.None)).Should().Be(0);

            await AssertCompactedRetentionWindowAsync(new RetentionWindowCheck(layer.LayerId, seeded.LiveId, now), sweeper);
        }
        finally
        {
            await replicas.RemoveAsync(replicaLowId);
            await replicas.RemoveAsync(replicaHighId);
            await ExecuteAsync("UPDATE honua.feature_change_prefix SET compacted_through = 0 WHERE singleton;");
        }
    }

    [IntegrationTest(Timeout = 120000)]
    public async Task FeatureChangeCompactor_BatchLeavesOlderChangeForObject_DoesNotPromoteNewestUpdateEarly()
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, 734308);
        var oldTime = DateTimeOffset.UtcNow.AddDays(-120);
        var now = DateTimeOffset.UtcNow.AddDays(120);

        await ExecuteAsync("DELETE FROM honua.replicas; DELETE FROM honua.gdb_versions; UPDATE honua.feature_change_prefix SET compacted_through = 0 WHERE singleton;");
        try
        {
            var objectId = await layer.InsertAsync("""{"name":"v1"}""");
            await UpdateFeatureAsync(layer.LayerId, objectId, """{"name":"v2"}""");
            await UpdateFeatureAsync(layer.LayerId, objectId, """{"name":"v3"}""");
            await ExecuteAsync($"UPDATE honua.feature_changes SET changed_at = '{oldTime:O}'::timestamptz WHERE layer_id = {layer.LayerId};");

            var compactor = CreateCompactor(TimeSpan.FromDays(90), now);
            (await compactor.CompactOnceAsync(batchSize: 1, CancellationToken.None)).Should().Be(1);

            var afterFirstBatch = await ReadLayerChangeRowsAsync(layer.LayerId);
            afterFirstBatch.Should().HaveCount(2, "batch_size=1 removes only one of the two older rows");
            afterFirstBatch.Count(static row => row.Operation == 1).Should().Be(1,
                "the newest update must not be promoted while the original insert is still present");
        }
        finally
        {
            await ExecuteAsync("UPDATE honua.feature_change_prefix SET compacted_through = 0 WHERE singleton;");
        }
    }

    private async Task<SeededCompactionHistory> SeedCompactionHistoryAsync(
        FeatureChangeTestLayer layer,
        DateTimeOffset oldTime)
    {
        var liveId = await layer.InsertAsync("""{"name":"live-v1"}""");
        await UpdateFeatureAsync(layer.LayerId, liveId, """{"name":"live-v2"}""");
        var deletedId = await layer.InsertAsync("""{"name":"gone-v1"}""");
        await DeleteFeatureAsync(layer.LayerId, deletedId);
        var lowCursor = await ReadHorizonAsync();

        await UpdateFeatureAsync(layer.LayerId, liveId, """{"name":"live-v3"}""");
        var highCursor = await ReadHorizonAsync();

        await ExecuteAsync($"UPDATE honua.feature_changes SET changed_at = '{oldTime:O}'::timestamptz WHERE layer_id = {layer.LayerId};");
        return new SeededCompactionHistory { LiveId = liveId, DeletedId = deletedId, LowCursor = lowCursor, HighCursor = highCursor };
    }

    private async Task AssertCompactedReplicaWindowAsync(int layerId, SeededCompactionHistory seeded)
    {
        var tracker = CreateTracker();
        (await tracker.GetCompactedThroughGenerationAsync()).Should().Be(seeded.LowCursor);

        var remainingRows = await ReadLayerChangeRowsAsync(layerId);
        remainingRows.Should().NotContain(row => row.ObjectId == seeded.DeletedId, "deleted object below lowCursor is dropped");
        var baselineRow = remainingRows.Where(row => row.Generation <= seeded.LowCursor).Should().ContainSingle().Which;
        baselineRow.ObjectId.Should().Be(seeded.LiveId);
        baselineRow.Operation.Should().Be(1);
        remainingRows.Should().Contain(row => row.ObjectId == seeded.LiveId && row.Generation == seeded.HighCursor);

        var genZero = await tracker.GetChangesSinceAsync(0, [layerId]);
        genZero.Should().ContainSingle(change => change.ObjectId == seeded.LiveId && change.Operation == FeatureChangeOperation.Insert);

        var replicaReader = new ReplicaReadService(tracker);
        var staleRead = await replicaReader.ReadPageAsync(new ReplicaReadPage
        {
            Source = new ReplicaReadSource
            {
                LayerId = layerId,
                Query = new FeatureQuery(),
                ObjectIds = NSubstitute.Substitute.For<IFeatureReader>(),
                Pages = NSubstitute.Substitute.For<IPagedFeatureReader>(),
            },
            Checkpoint = seeded.LowCursor - 1,
            PageSize = 10,
        }, CancellationToken.None);
        staleRead.Should().BeNull("a cursor older than compacted_through must resync instead of serving a partial delta");
    }

    private async Task AssertCompactedRetentionWindowAsync(
        RetentionWindowCheck check,
        SharedStateRetentionSweeper sweeper)
    {
        await UpdateFeatureAsync(check.LayerId, check.LiveId, """{"name":"live-fresh"}""");
        var freshGen = await ReadHorizonAsync();
        await ExecuteAsync($"UPDATE honua.feature_changes SET changed_at = '{check.Now.AddMinutes(-5):O}'::timestamptz WHERE layer_id = {check.LayerId} AND generation = {freshGen};");

        (await sweeper.SweepAsync(CancellationToken.None)).Should().BeGreaterThanOrEqualTo(1);
        var tracker = CreateTracker();
        (await tracker.GetCompactedThroughGenerationAsync()).Should().Be(freshGen - 1);
        (await tracker.GetCommittedGenerationAsync()).Should().BeGreaterThanOrEqualTo(freshGen);

        var afterNoReplicaRows = await ReadLayerChangeRowsAsync(check.LayerId);
        afterNoReplicaRows.Should().Contain(row => row.ObjectId == check.LiveId && row.Generation == freshGen);
        afterNoReplicaRows.Where(row => row.Generation < freshGen).Should().ContainSingle(row => row.ObjectId == check.LiveId && row.Operation == 1);
    }

    private PostgresFeatureChangeCompactor CreateCompactor(TimeSpan? featureChangeHistory, DateTimeOffset now)
        => new(
            new JobStoreDatabase(database.DataSource),
            Options.Create(new ControlPlaneRetentionOptions { FeatureChangeHistory = featureChangeHistory }),
            new FixedTimeProvider(now));

    private SharedStateRetentionSweeper CreateCompactionSweeper(TimeSpan? featureChangeHistory, DateTimeOffset now)
        => new(
            [CreateCompactor(featureChangeHistory, now)],
            Options.Create(new JobStoreOptions { RetentionSweepBatchSize = 2 }));

    private static Task UpsertCompactionReplicaAsync(
        PostgresReplicaRepository replicas,
        CompactionReplicaSeed seed)
        => replicas.UpsertAsync(new ReplicaRecord
        {
            ReplicaId = seed.ReplicaId,
            ReplicaName = seed.ReplicaId,
            ServiceId = "compact-test",
            SyncModel = "perReplica",
            LayerIds = [seed.LayerId],
            CreatedAt = seed.Timestamp,
            LastSyncTime = seed.Timestamp,
            LastSyncGeneration = seed.Cursor,
            UploadBaseGeneration = 0,
        });

    private sealed record SeededCompactionHistory
    {
        public required long LiveId { get; init; }
        public required long DeletedId { get; init; }
        public required long LowCursor { get; init; }
        public required long HighCursor { get; init; }
    }

    private sealed record CompactionReplicaSeed
    {
        public required string ReplicaId { get; init; }
        public required int LayerId { get; init; }
        public required DateTimeOffset Timestamp { get; init; }
        public required long Cursor { get; init; }
    }

    private readonly record struct RetentionWindowCheck(int LayerId, long LiveId, DateTimeOffset Now);

    private async Task UpdateFeatureAsync(int layerId, long objectId, string attributesJson)
    {
        await using var command = database.DataSource.CreateCommand("""
            UPDATE honua.features
            SET attributes = @attrs::jsonb
            WHERE layer_id = @layer AND objectid = @oid
            """);
        command.Parameters.AddWithValue("layer", layerId);
        command.Parameters.AddWithValue("oid", objectId);
        command.Parameters.AddWithValue("attrs", attributesJson);
        await command.ExecuteNonQueryAsync();
    }

    private async Task DeleteFeatureAsync(int layerId, long objectId)
    {
        await using var command = database.DataSource.CreateCommand("""
            DELETE FROM honua.features
            WHERE layer_id = @layer AND objectid = @oid
            """);
        command.Parameters.AddWithValue("layer", layerId);
        command.Parameters.AddWithValue("oid", objectId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<(long ObjectId, short Operation, long Generation)>> ReadLayerChangeRowsAsync(int layerId)
    {
        await using var command = database.DataSource.CreateCommand("""
            SELECT objectid, operation, generation
            FROM honua.feature_changes
            WHERE layer_id = @layer AND version_id IS NULL
            ORDER BY generation ASC
            """);
        command.Parameters.AddWithValue("layer", layerId);
        var rows = new List<(long ObjectId, short Operation, long Generation)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add((reader.GetInt64(0), reader.GetInt16(1), reader.GetInt64(2)));
        }

        return rows;
    }

    private static Task<ReplicaRecord> RegisterReplicaAsync(PostgresReplicaRepository replicas, int layerId)
        => replicas.RegisterAtCurrentGenerationAsync(new ReplicaRecord
        {
            ReplicaId = Guid.NewGuid().ToString("N"),
            ReplicaName = "horizon",
            ServiceId = "horizon",
            SyncModel = "perReplica",
            LayerIds = [layerId],
            CreatedAt = DateTimeOffset.UtcNow,
            LastSyncTime = DateTimeOffset.UtcNow,
            LastSyncGeneration = 0
        });

    private PostgresChangeTracker CreateTracker() => new(Connections());

    private PostgresFeatureChangeLog CreateLog() => CreateLog(new RealtimeOptions(), TimeProvider.System);

    private PostgresFeatureChangeLog CreateLog(RealtimeOptions options, TimeProvider time)
        => new(new JobStoreDatabase(database.DataSource), new RealtimeCapabilityLimits(Options.Create(options)), time);

    private static async Task InsertUnpublishedAsync(FeatureChangeTestLayer layer, int count)
    {
        for (var index = 0; index < count; index++)
        {
            await layer.InsertAsync("""{"name":"not yet published"}""");
        }
    }

    private Task PinHorizonAsync(long generation)
        => ExecuteAsync($"""
            CREATE OR REPLACE FUNCTION honua.feature_change_read_horizon()
            RETURNS BIGINT LANGUAGE sql STABLE AS $$ SELECT {generation}::BIGINT $$;
            """);

    private TestDatabaseConnectionProvider Connections() => new(database.DataSource);

    // One publication, as a realtime head read does, then the horizon.
    private async Task<long> ReadHorizonAsync()
    {
        await using (var publish = database.DataSource.CreateCommand("SELECT honua.publish_feature_change_prefix()"))
        {
            await publish.ExecuteScalarAsync();
        }

        await using var command = database.DataSource.CreateCommand("SELECT honua.feature_change_read_horizon()");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = database.DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
