// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;
using Honua.Core.Features.Temporal.Services;
using Honua.Db.Postgres.Features.FeatureStore;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Server.Features.ControlPlane;
using Honua.Server.Tests.Infrastructure;
using Honua.Server.Tests.Realtime;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Microsoft.Extensions.Options;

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
    public async Task ResolveCheckpoint_TimestampAfterCompactedHistory_CoversTheCompactedRange()
    {
        await using var layer = await FeatureChangeTestLayer.CreateAsync(database, 736102);
        await using var otherLayer = await FeatureChangeTestLayer.CreateAsync(database, 736103);
        await layer.InsertAsync("""{"name":"early"}""");
        var otherObjectId = await otherLayer.InsertAsync("""{"name":"superseded"}""");
        await otherLayer.UpdateAsync(otherObjectId, """{"name":"last compacted change"}""");
        var compactedThrough = await layer.HeadAsync();
        await CompactAllAsync();
        await otherLayer.InsertAsync("""{"name":"first retained change"}""");

        (await ResolveTimestampAsync(layer.LayerId, DateTimeOffset.UtcNow.AddMinutes(5))).Should().Be(compactedThrough);
        (await ResolveTimestampAsync(layer.LayerId, DateTimeOffset.UtcNow.AddDays(-1))).Should().BeLessThan(compactedThrough);
    }

    private async Task RollbackAsync(int storageLayerId, long generation)
    {
        var connections = Connections();
        var runner = new TemporalRollbackRunner(
            new PostgresTemporalHistoryStore(connections),
            CreateFeatureStore(),
            new PostgresChangeTracker(connections),
            new InlineJobSink());
        await runner.SubmitRollbackAsync(
            "svc", 0, storageLayerId,
            new ResolvedTemporalCheckpoint(TemporalCheckpoint.ForGeneration(generation), generation),
            "test");
    }

    private Task<long?> ResolveTimestampAsync(int storageLayerId, DateTimeOffset timestamp)
        => new PostgresTemporalHistoryStore(Connections()).ResolveCheckpointGenerationAsync(
            storageLayerId,
            TemporalCheckpointKind.Timestamp,
            timestamp.ToString("O", CultureInfo.InvariantCulture),
            long.MaxValue);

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

    private sealed class InlineJobSink : ITemporalCorrectiveJobSink
    {
        public async Task<(string JobId, string Status)> SubmitAsync(
            TemporalCorrectiveJob job, CancellationToken cancellationToken = default)
        {
            await job.Work(cancellationToken);
            return ("inline", "Completed");
        }
    }

    private sealed class FutureTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddDays(120);
    }
}
