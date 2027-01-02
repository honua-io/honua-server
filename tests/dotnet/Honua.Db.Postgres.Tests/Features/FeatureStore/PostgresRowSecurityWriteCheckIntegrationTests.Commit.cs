// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresRowSecurityWriteCheckIntegrationTests
{
    [IntegrationTheory]
    [InlineData(ReplicaRowOrder.Unordered, CommitFailure.Rejected, "RAISE EXCEPTION 'commit-failure' USING ERRCODE = '23514';")]
    [InlineData(ReplicaRowOrder.Unordered, CommitFailure.Unknown, "PERFORM pg_terminate_backend(pg_backend_pid());")]
    [InlineData(ReplicaRowOrder.Ordered, CommitFailure.Rejected, "RAISE EXCEPTION 'commit-failure' USING ERRCODE = '23514';")]
    [InlineData(ReplicaRowOrder.Ordered, CommitFailure.Unknown, "PERFORM pg_terminate_backend(pg_backend_pid());")]
    public async Task ApplyEdits_ReplicaRowCommitFailure_PreservesCommitUncertainty(ReplicaRowOrder order, CommitFailure failure, string failureSql)
    {
        await InstallDeferredCommitFailureAsync(failureSql);
        using var origin = ReplicaUploadOriginScope.Begin("commit-outcome-test");
        var feature = Row(0, "north", "commit-failure");
        var batch = order == ReplicaRowOrder.Ordered
            ? FeatureEditBatch.Create(operations: [FeatureEditOperation.Create(feature)])
            : FeatureEditBatch.Create(creates: [feature]);

        var result = await _store.ApplyEditsAsync(LayerId, batch);

        var operation = result.CreateResults.Should().ContainSingle().Subject;
        operation.IsSuccess.Should().BeFalse();
        operation.IsCommitOutcomeUnknown.Should().Be(failure == CommitFailure.Unknown,
            "a terminal response during COMMIT cannot establish whether the edit committed");
        operation.ErrorMessage.Should().NotContain("commit-failure");
        (await CountRowsAsync("north")).Should().Be(1);
    }

    [IntegrationTest]
    public async Task WriterTransaction_WhenTheConnectionIsLost_RollsBackWithoutHidingTheLoss()
    {
        await InstallConnectionLossAsync();
        var transaction = await _store.BeginTransactionAsync(IsolationLevel.ReadCommitted);

        var write = () => transaction.ApplyEditsAsync(LayerId, FeatureEditBatch.Create(creates: [Row(0, "north", "lost")]));
        await write.Should().ThrowAsync<NpgsqlException>();

        var rollBackAndDispose = async () =>
        {
            await transaction.RollbackAsync();
            await transaction.DisposeAsync();
        };
        await rollBackAndDispose.Should().NotThrowAsync();
    }

    private Task InstallConnectionLossAsync()
        => fixture.ExecuteAsync($$"""
            CREATE FUNCTION "{{_schema}}".end_connection() RETURNS trigger LANGUAGE plpgsql
                AS $body$ BEGIN PERFORM pg_terminate_backend(pg_backend_pid()); RETURN NEW; END; $body$;
            CREATE TRIGGER end_connection BEFORE INSERT ON "{{_schema}}".features
                FOR EACH ROW EXECUTE FUNCTION "{{_schema}}".end_connection();
            """);

    public enum ReplicaRowOrder { Unordered, Ordered }

    public enum CommitFailure { Rejected, Unknown }

    private Task InstallDeferredCommitFailureAsync(string failureSql)
    {
        return fixture.ExecuteAsync($$"""
            CREATE FUNCTION "{{_schema}}".reject_commit() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
                {{failureSql}}
                RETURN NEW;
            END;
            $body$;
            CREATE CONSTRAINT TRIGGER reject_commit
                AFTER INSERT ON "{{_schema}}".features
                DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION "{{_schema}}".reject_commit();
            """);
    }
}
