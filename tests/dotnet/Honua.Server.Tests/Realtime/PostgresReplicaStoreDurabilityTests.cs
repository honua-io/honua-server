// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Server.Tests.Realtime;

// Each store stands for a separate ECS task: it keeps no replica state of its own, only the shared database.
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.SynchronizeReplica)]
public sealed class PostgresReplicaStoreDurabilityTests(FeatureChangeDatabaseFixture database)
    : IClassFixture<FeatureChangeDatabaseFixture>
{
    [IntegrationTest(Timeout = 120000)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task ReplicaRegisteredOnOneTask_IsVisibleAndSynchronizedOnAnother()
    {
        var taskA = CreateStore(database.DataSource);
        var taskB = CreateStore(database.DataSource);
        var registered = await taskA.RegisterAtCurrentGenerationAsync(NewReplica());

        try
        {
            var observed = await taskB.GetAsync(registered.ReplicaId);
            observed.Should().NotBeNull();
            observed!.LastSyncGeneration.Should().Be(registered.LastSyncGeneration);
            (await taskB.ListByServiceAsync(registered.ServiceId)).Should().ContainSingle()
                .Which.ReplicaId.Should().Be(registered.ReplicaId);

            var synchronized = NextSync(registered);
            (await taskB.TrySetSyncStateAsync(
                synchronized, registered.LastSyncGeneration, registered.UploadBaseGeneration)).Should().BeTrue();
            (await taskA.TrySetSyncStateAsync(
                synchronized with { LastSyncGeneration = registered.LastSyncGeneration + 2 },
                registered.LastSyncGeneration,
                registered.UploadBaseGeneration)).Should().BeFalse("the database rejects a stale cursor from another task");
        }
        finally
        {
            await taskA.RemoveAsync(registered.ReplicaId);
        }
    }

    [IntegrationTest(Timeout = 120000)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task ReplicaCursor_SurvivesARestartWithANewConnectionPool()
    {
        var registered = await CreateStore(database.DataSource).RegisterAtCurrentGenerationAsync(NewReplica());
        var synchronized = NextSync(registered);
        await CreateStore(database.DataSource).TrySetSyncStateAsync(
            synchronized, registered.LastSyncGeneration, registered.UploadBaseGeneration);

        await using var restartedPool = NpgsqlDataSource.Create(database.ConnectionString);
        var restartedTask = CreateStore(restartedPool);
        var afterRestart = await restartedTask.GetAsync(registered.ReplicaId);

        afterRestart.Should().NotBeNull();
        afterRestart!.LastSyncGeneration.Should().Be(synchronized.LastSyncGeneration);
        afterRestart.UploadBaseGeneration.Should().Be(synchronized.UploadBaseGeneration);
        afterRestart.OwnerId.Should().Be("field-user-1");
        (await restartedTask.RemoveAsync(registered.ReplicaId)).Should().BeTrue();
        (await CreateStore(database.DataSource).GetAsync(registered.ReplicaId)).Should().BeNull();
    }

    [IntegrationTest(Timeout = 120000)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/replicas")]
    public async Task ListByService_IgnoresTheCaseOfTheServiceName()
    {
        var store = CreateStore(database.DataSource);
        var registered = await store.RegisterAtCurrentGenerationAsync(NewReplica());

        try
        {
            (await store.ListByServiceAsync(registered.ServiceId.ToUpperInvariant())).Should().ContainSingle()
                .Which.ReplicaId.Should().Be(registered.ReplicaId);
            (await store.ListByServiceAsync($"{registered.ServiceId}-other")).Should().BeEmpty();
        }
        finally
        {
            await store.RemoveAsync(registered.ReplicaId);
        }
    }

    private static ReplicaState NewReplica()
    {
        var createdAt = DateTimeOffset.UtcNow;
        return new ReplicaState(
            ReplicaId: Guid.NewGuid().ToString("D"),
            ReplicaName: "Mobile Crew",
            ServiceId: $"sync-durability-{Guid.NewGuid():N}",
            SyncModel: "perReplica",
            LayerIds: [0],
            CreatedAt: createdAt,
            OwnerId: "field-user-1");
    }

    private static ReplicaState NextSync(ReplicaState registered) => registered with
    {
        LastSyncTime = registered.LastSyncTime.AddMinutes(5),
        LastSyncGeneration = registered.LastSyncGeneration + 3,
        UploadBaseGeneration = registered.LastSyncGeneration + 1
    };

    private static RepositoryReplicaStore CreateStore(NpgsqlDataSource dataSource)
        => new(new PostgresReplicaRepository(new TestDatabaseConnectionProvider(dataSource)));
}
