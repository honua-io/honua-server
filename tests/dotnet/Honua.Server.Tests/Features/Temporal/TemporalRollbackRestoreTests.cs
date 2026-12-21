// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;
using Honua.Core.Features.Temporal.Services;
using Honua.Db.Postgres.Features.FeatureStore;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Server.Features.ControlPlane;
using Honua.Server.Tests.Infrastructure;
using Honua.Server.Tests.Realtime;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Temporal;

// Runs rollbacks with the real change log, compactor and feature writer in a private migrated database.
[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class TemporalRollbackRestoreTests(FeatureChangeDatabaseFixture database)
    : IClassFixture<FeatureChangeDatabaseFixture>
{
    private const string Schema = "honua";

    [IntegrationTest(Timeout = 120000)]
    public async Task Rollback_ToCheckpointOlderThanCompactedHistory_IsRefusedAndKeepsTheFeature()
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, 736101);
        var objectId = await layer.InsertAsync("""{"name":"early"}""");
        var checkpoint = await layer.HeadAsync();
        await layer.UpdateAsync(objectId, """{"name":"later"}""");
        await CompactAllAsync();

        var rollback = () => RollbackAsync(layer.LayerId, checkpoint);

        await rollback.Should().ThrowAsync<TemporalValidationException>();
        (await ReadLayerAsync(layer.LayerId)).Should().ContainKey(objectId);
    }

    [IntegrationTest(Timeout = 120000)]
    public async Task ResolveCheckpoint_TimestampInQuietTimeAfterCompaction_CoversTheCompactedRangeAndRollsBack()
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, 736102);
        await using var otherLayer = await FeatureChangeTestLayer.CreateAsync(database, 736103);
        var objectId = await layer.InsertAsync("""{"name":"early"}""");
        await layer.UpdateAsync(objectId, """{"name":"kept"}""");
        await otherLayer.InsertAsync("""{"name":"last compacted change"}""");
        var compactedThrough = await layer.HeadAsync();
        await CompactAllAsync();
        var quietTime = DateTimeOffset.UtcNow;
        var expected = await ReadLayerAsync(layer.LayerId);

        (await ResolveTimestampAsync(layer.LayerId, quietTime)).Should().Be(compactedThrough);
        (await ResolveTimestampAsync(layer.LayerId, quietTime.AddDays(-1))).Should().BeLessThan(compactedThrough);
        (await ReadRevisionsAsync(layer.LayerId, objectId)).Should().ContainSingle()
            .Which.Generation.Should().BeLessThanOrEqualTo(compactedThrough);

        await layer.InsertAsync("""{"name":"bad import"}""");
        var checkpoint = await ResolveTimestampAsync(layer.LayerId, quietTime);
        checkpoint.Should().Be(compactedThrough);
        await RollbackAsync(layer.LayerId, checkpoint!.Value);

        (await ReadLayerAsync(layer.LayerId)).Should().BeEquivalentTo(expected);
    }

    [IntegrationTest(Timeout = 120000)]
    public async Task UpgradeOfCompactedHistory_DoesNotDateTheCompactedRangeFromSurvivingChanges()
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, 736106);
        await using var otherLayer = await FeatureChangeTestLayer.CreateAsync(database, 736107);
        await layer.InsertAsync("""{"name":"kept"}""");
        var beforeDroppedChanges = DateTimeOffset.UtcNow;
        var dropped = await otherLayer.InsertAsync("""{"name":"dropped"}""");
        await otherLayer.DeleteAsync(dropped);
        var compactedThrough = await layer.HeadAsync();
        await CompactAllAsync();
        await ExecuteAsync("ALTER TABLE honua.feature_change_prefix DROP COLUMN compacted_through_changed_at");

        await ExecuteAsync(await File.ReadAllTextAsync(
            RepositoryPaths.Resolve("src", "Honua.Server", "Migrations", "277_RecordFeatureChangeCompactionTime.sql")));

        (await ResolveTimestampAsync(layer.LayerId, beforeDroppedChanges)).Should().NotBe(compactedThrough);
    }

    [IntegrationTest(Timeout = 120000)]
    public async Task Rollback_AfterInsertUpdateAndDelete_RestoresTheCheckpointState()
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, 736104);
        var updated = await layer.InsertAsync("""{"name":"updated","height":12.50,"tags":["a","b"],"note":null}""");
        var moved = await layer.InsertAsync("""{"name":"moved"}""");
        var deleted = await layer.InsertAsync("""{"name":"deleted","count":3}""");
        var untouched = await layer.InsertAsync("""{"name":"untouched"}""");
        var checkpoint = await layer.HeadAsync();
        var expected = await ReadLayerAsync(layer.LayerId);

        await layer.UpdateAsync(updated, """{"name":"changed","added":true}""");
        await layer.ClearGeometryAsync(moved);
        await layer.DeleteAsync(deleted);
        await layer.InsertAsync("""{"name":"bad import"}""");
        var transient = await layer.InsertAsync("""{"name":"transient"}""");
        await layer.DeleteAsync(transient);

        await RollbackAsync(layer.LayerId, checkpoint);

        var restored = await ReadLayerAsync(layer.LayerId);
        restored.Should().BeEquivalentTo(expected);
        restored.Keys.Should().BeEquivalentTo([updated, moved, deleted, untouched]);
    }

    [IntegrationTest(Timeout = 120000)]
    public async Task Rollback_WhenHistoryKeptNoImageOfAnUpdate_IsRefusedAndChangesNothing()
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, 736105);
        var objectId = await layer.InsertAsync("""{"name":"before"}""");
        var checkpoint = await layer.HeadAsync();
        await layer.UpdateAsync(objectId, """{"name":"after"}""");
        await layer.InsertAsync("""{"name":"added later"}""");
        await ExecuteAsync($"UPDATE honua.feature_changes SET pre_attributes = NULL, pre_geometry = NULL WHERE layer_id = {layer.LayerId}");
        var before = await ReadLayerAsync(layer.LayerId);

        var rollback = () => RollbackAsync(layer.LayerId, checkpoint);

        await rollback.Should().ThrowAsync<TemporalRollbackNotPermittedException>();
        (await ReadLayerAsync(layer.LayerId)).Should().BeEquivalentTo(before);
    }

    private async Task RollbackAsync(int storageLayerId, long generation)
    {
        var connections = Connections();
        var execution = new TemporalRollbackExecution(new TemporalRollbackDependencies
        {
            HistoryStore = new PostgresTemporalHistoryStore(connections),
            FeatureWriter = CreateFeatureStore(),
            ChangeTracker = new PostgresChangeTracker(connections),
            Announcer = Substitute.For<ITemporalRollbackAnnouncer>()
        });
        await execution.RunAsync(
            new TemporalRollbackSubmission
            {
                ServiceId = "svc",
                LayerId = 0,
                StorageLayerId = storageLayerId,
                Publication = new MetadataV2Layer
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "pub", Name = "layer" },
                    ServiceId = "svc",
                    ResourceId = "res",
                    LayerIndex = 0
                },
                Resource = new MetadataV2Object { Metadata = new MetadataV2ObjectMetadata { Id = "res", Name = "layer" } },
                Target = new ResolvedTemporalCheckpoint(TemporalCheckpoint.ForGeneration(generation), generation)
            },
            CancellationToken.None);
    }

    private Task<long?> ResolveTimestampAsync(int storageLayerId, DateTimeOffset timestamp)
        => new PostgresTemporalHistoryStore(Connections()).ResolveCheckpointGenerationAsync(
            storageLayerId,
            TemporalCheckpointKind.Timestamp,
            timestamp.ToString("O", CultureInfo.InvariantCulture),
            long.MaxValue);

    private Task<IReadOnlyList<TemporalChangeRecord>> ReadRevisionsAsync(int storageLayerId, long objectId)
        => new PostgresTemporalHistoryStore(Connections()).GetFeatureRevisionsAsync(new TemporalFeatureRevisionQuery
        {
            StorageLayerId = storageLayerId,
            ObjectId = objectId,
            AfterGeneration = 0,
            ThroughGeneration = long.MaxValue,
            Limit = 10
        });

    private async Task CompactAllAsync()
    {
        var compactor = new PostgresFeatureChangeCompactor(
            new JobStoreDatabase(database.DataSource),
            Options.Create(new ControlPlaneRetentionOptions { FeatureChangeHistory = TimeSpan.FromDays(90) }),
            new FutureTimeProvider());
        await compactor.CompactOnceAsync(1000, CancellationToken.None);
    }

    private async Task<Dictionary<long, (string Attributes, string? Geometry)>> ReadLayerAsync(int layerId)
    {
        await using var command = database.DataSource.CreateCommand("""
            SELECT objectid, attributes::text, encode(ST_AsEWKB(geometry::geometry), 'hex')
            FROM honua.features WHERE layer_id = @layer
            """);
        command.Parameters.AddWithValue("layer", layerId);
        var features = new Dictionary<long, (string, string?)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            features[reader.GetInt64(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
        }

        return features;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var command = database.DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private TestDatabaseConnectionProvider Connections() => new(database.DataSource);

    private PostgresFeatureStoreRefactored CreateFeatureStore()
    {
        var connections = Connections();
        var pools = new DefaultObjectPoolProvider();
        var dictionaryPool = pools.Create(new DictionaryPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var cacheManager = new FeatureCacheManager(connections, NullLogger<FeatureCacheManager>.Instance, Schema);
        var queryBuilder = new FeatureQueryBuilder(
            pools.Create(new Microsoft.Extensions.ObjectPool.StringBuilderPooledObjectPolicy()), geometryProcessor, Schema);
        var dataAccess = new FeatureDataAccess(new FeatureDataAccessDependencies(
            connections,
            geometryProcessor,
            cacheManager,
            dictionaryPool,
            StatementCache: null,
            Logger: NullLogger<FeatureDataAccess>.Instance,
            PerformanceOptions: null,
            LimitsOptions: null,
            PerformanceMonitor: null,
            SchemaName: Schema));
        return new PostgresFeatureStoreRefactored(
            queryBuilder, dataAccess, cacheManager, connections, dictionaryPool,
            connectionEncryptionService: null, filterExpressionService: null);
    }

    private sealed class FutureTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddDays(120);
    }
}
