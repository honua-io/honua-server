// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;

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
        var dataAccess = PostgresRowSecurityWriteCheckIntegrationTests.CreateDataAccessContext(fixture, _schema).DataAccess;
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

        var persistedIds = new List<long>();
        await using var conn = await fixture.DataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT objectid FROM \"{_schema}\".features ORDER BY objectid";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            persistedIds.Add(reader.GetInt64(0));
        }

        persistedIds.Should().Equal(7001L, 7002L);
    }

    [IntegrationTest]
    public async Task RunRowMutationWithSavepoint_RollbackEmptyingPendingBlobs_ClearsStagedTransaction()
    {
        var dataAccess = PostgresRowSecurityWriteCheckIntegrationTests.CreateDataAccessContext(fixture, _schema).DataAccess;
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
    public async Task RunRowMutationWithSavepoint_RollbackPreservingEarlierStagedBlob_KeepsTransactionOwned()
    {
        var dataAccess = PostgresRowSecurityWriteCheckIntegrationTests.CreateDataAccessContext(fixture, _schema).DataAccess;
        await using var conn1 = await fixture.DataSource.OpenConnectionAsync();
        await using var tx1 = await conn1.BeginTransactionAsync();
        dataAccess.StageAttachmentBlobs(tx1, [new DeletedAttachmentBlob(LayerId, 1L, "earlier-key")]);

        var act = () => dataAccess.RunRowMutationWithSavepointAsync<int>(
            new FeatureDataAccess.EvidenceMutationContext(conn1, tx1),
            (_, transaction, _) =>
            {
                dataAccess.StageAttachmentBlobs(transaction!, [new DeletedAttachmentBlob(LayerId, 2L, "failed-key")]);
                throw new InvalidOperationException("second row failed");
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("second row failed");

        await using var conn2 = await fixture.DataSource.OpenConnectionAsync();
        await using var tx2 = await conn2.BeginTransactionAsync();
        var stageOnOtherTx = () => dataAccess.StageAttachmentBlobs(tx2, [new DeletedAttachmentBlob(LayerId, 3L, "other-key")]);
        stageOnOtherTx.Should().Throw<InvalidOperationException>()
            .WithMessage("*different edit transaction*");

        await tx2.RollbackAsync();
        await tx1.RollbackAsync();
    }

    [IntegrationTest]
    public async Task RunRowMutationWithSavepoint_BrokenConnection_PreservesOriginalMutationException()
    {
        var dataAccess = PostgresRowSecurityWriteCheckIntegrationTests.CreateDataAccessContext(fixture, _schema).DataAccess;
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
}
