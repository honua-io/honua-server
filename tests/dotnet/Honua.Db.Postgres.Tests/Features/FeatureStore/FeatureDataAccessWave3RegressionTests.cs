// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Db.Postgres.Features.FeatureStore;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.ObjectPool;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[Collection("Database")]
public sealed class FeatureDataAccessWave3RegressionTests(PostgresFixture fixture) : IAsyncLifetime
{
    private const int LayerId = 61033;
    private string _schema = null!;

    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaInternalAsync(nameof(FeatureDataAccessWave3RegressionTests), applySeed: false);
        await fixture.ExecuteAsync($$"""
            CREATE TABLE "{{_schema}}".features (
                objectid bigserial PRIMARY KEY,
                layer_id integer NOT NULL,
                geometry geometry,
                attributes jsonb NOT NULL DEFAULT '{}'::jsonb);
            SELECT setval(pg_get_serial_sequence('"{{_schema}}".features', 'objectid'), 100);
            """);
    }

    public Task DisposeAsync() => fixture.DropSchemaAsync(_schema);

    [IntegrationTest]
    public async Task ApplyEdits_NonTransactionalCreatesWithOwnIds_PreservesExplicitObjectIds()
    {
        var dataAccess = CreateDataAccess();
        var batch = FeatureEditBatch.Create(
            creates:
            [
                Feature.Create(7001, null, ImmutableDictionary<string, object?>.Empty.Add("name", "a")) with { CreateUnderOwnId = true },
                Feature.Create(7002, null, ImmutableDictionary<string, object?>.Empty.Add("name", "b")) with { CreateUnderOwnId = true },
            ],
            rollbackOnFailure: false);

        var result = await dataAccess.ApplyEditsAsync(LayerId, batch, CancellationToken.None);

        result.CreateResults.Should().HaveCount(2);
        result.CreateResults.Should().OnlyContain(static r => r.IsSuccess);
        result.CreateResults.Select(static r => r.ObjectId).Should().Equal(7001L, 7002L);
    }

    [IntegrationTest]
    public async Task RunRowMutationWithSavepoint_RollbackEmptyingPendingBlobs_ClearsStagedTransaction()
    {
        var dataAccess = CreateDataAccess();
        await using var conn1 = await fixture.DataSource.OpenConnectionAsync();
        await using var tx1 = await conn1.BeginTransactionAsync();

        var act = () => dataAccess.RunRowMutationWithSavepointAsync<int>(
            new FeatureDataAccess.EvidenceMutationContext(conn1, tx1),
            (_, transaction, _) =>
            {
                dataAccess.StageAttachmentBlobs(transaction!, [new DeletedAttachmentBlob(LayerId, 1L, "key-1")]);
                throw new InvalidOperationException("row failed");
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("row failed");
        await tx1.RollbackAsync();

        await using var conn2 = await fixture.DataSource.OpenConnectionAsync();
        await using var tx2 = await conn2.BeginTransactionAsync();

        var stageOnNextTx = () => dataAccess.StageAttachmentBlobs(tx2, [new DeletedAttachmentBlob(LayerId, 2L, "key-2")]);
        stageOnNextTx.Should().NotThrow();
        await tx2.RollbackAsync();
    }

    [IntegrationTest]
    public async Task RunRowMutationWithSavepoint_BrokenConnection_PreservesOriginalMutationException()
    {
        var dataAccess = CreateDataAccess();
        await using var conn = await fixture.DataSource.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var act = () => dataAccess.RunRowMutationWithSavepointAsync<int>(
            new FeatureDataAccess.EvidenceMutationContext(conn, tx),
            async (connection, _, _) =>
            {
                await connection.CloseAsync();
                throw new InvalidOperationException("original mutation failure");
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("original mutation failure");
    }

    private FeatureDataAccess CreateDataAccess()
    {
        var connections = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        connections.OpenConnectionAsync(Arg.Any<CancellationToken>()).Returns(async call =>
            (DbConnection)await fixture.DataSource.OpenConnectionAsync(call.Arg<CancellationToken>()));
        connections.OpenTransactionAsync(Arg.Any<IsolationLevel>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            DbConnection connection = await fixture.DataSource.OpenConnectionAsync(call.Arg<CancellationToken>());
            DbTransaction transaction = await connection.BeginTransactionAsync(call.Arg<IsolationLevel>(), call.Arg<CancellationToken>());
            return (connection, transaction);
        });

        var cacheManager = Substitute.For<IFeatureCacheManager>();
        cacheManager.GetGeometryStorageTypeAsync(Arg.Any<CancellationToken>()).Returns(GeometryStorageType.Geometry);
        cacheManager.GetLayerSridAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns((int?)null);

        var dictionaryPool = new DefaultObjectPoolProvider().Create(new DefaultPooledObjectPolicy<Dictionary<string, object?>>());
        return new FeatureDataAccess(new FeatureDataAccessDependencies(
            connections,
            new GeometryProcessor(),
            cacheManager,
            dictionaryPool,
            null,
            NullLogger<FeatureDataAccess>.Instance,
            null,
            null,
            null,
            _schema));
    }
}
