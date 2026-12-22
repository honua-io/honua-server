// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureDataAccessCreateBatchFallbackTests
{
    [Fact]
    public async Task ExecuteAdaptiveNonTransactionalCreateBatchAsync_SplitsFailingBatchUntilSubBatchesSucceed()
    {
        var attemptedBatchSizes = new List<int>();

        var result = await FeatureDataAccess.ExecuteAdaptiveNonTransactionalCreateBatchAsync(
            ImmutableArray.Create(1, 2, 3, 4),
            (batch, _) =>
            {
                attemptedBatchSizes.Add(batch.Length);
                if (batch.Length > 2)
                {
                    throw new ValidationException("simulated batch failure");
                }

                return Task.FromResult(batch.Select(static item => (long)item * 10).ToImmutableArray());
            },
            (_, _) => throw new Xunit.Sdk.XunitException("single-item fallback should not be used"),
            static (item, createdId) => EditOperationResult.Success(createdId, item.ToString(CultureInfo.InvariantCulture)),
            CancellationToken.None);

        result.createdIds.Should().Equal([10L, 20L, 30L, 40L]);
        result.results.Should().OnlyContain(static outcome => outcome.IsSuccess);
        attemptedBatchSizes.Should().Equal([4, 2, 2]);
    }

    [Fact]
    public async Task ExecuteAdaptiveNonTransactionalCreateBatchAsync_IsolatesSingleFailingFeature()
    {
        var singleCreateAttempts = new List<int>();

        var result = await FeatureDataAccess.ExecuteAdaptiveNonTransactionalCreateBatchAsync(
            ImmutableArray.Create(1, 2, 3, 4),
            (batch, _) =>
            {
                if (batch.Contains(3) && batch.Length > 1)
                {
                    throw new ValidationException("simulated mixed batch failure");
                }

                return Task.FromResult(batch.Select(static item => (long)item * 10).ToImmutableArray());
            },
            (item, _) =>
            {
                singleCreateAttempts.Add(item);
                return Task.FromResult(item == 3
                    ? ((long?)null, EditOperationResult.Failure("Invalid feature data."))
                    : ((long?)item * 10, EditOperationResult.Success(item * 10, item.ToString(CultureInfo.InvariantCulture))));
            },
            static (item, createdId) => EditOperationResult.Success(createdId, item.ToString(CultureInfo.InvariantCulture)),
            CancellationToken.None);

        result.createdIds.Should().Equal([10L, 20L, 40L]);
        result.results.Should().HaveCount(4);
        result.results[0].IsSuccess.Should().BeTrue();
        result.results[1].IsSuccess.Should().BeTrue();
        result.results[2].IsSuccess.Should().BeFalse();
        result.results[2].ErrorMessage.Should().Be("Invalid feature data.");
        result.results[3].IsSuccess.Should().BeTrue();
        singleCreateAttempts.Should().Equal([3, 4]);
    }

    [Fact]
    public async Task ExecuteAdaptiveNonTransactionalCreateBatchAsync_CancelledBatchInsert_DoesNotSplit()
    {
        using var cts = new CancellationTokenSource();

        var act = () => FeatureDataAccess.ExecuteAdaptiveNonTransactionalCreateBatchAsync(
            ImmutableArray.Create(1, 2, 3, 4),
            (_, ct) =>
            {
                cts.Cancel();
                throw new OperationCanceledException(ct);
            },
            (_, _) => throw new Xunit.Sdk.XunitException("a cancelled batch insert must not be split"),
            static (item, createdId) => EditOperationResult.Success(createdId, item.ToString(CultureInfo.InvariantCulture)),
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ExecuteAdaptiveNonTransactionalCreateBatchAsync_CancelledRightHalf_KeepsCommittedLeftPrefix()
    {
        using var cts = new CancellationTokenSource();

        var result = await FeatureDataAccess.ExecuteAdaptiveNonTransactionalCreateBatchAsync(
            ImmutableArray.Create(1, 2, 3, 4),
            (batch, _) =>
            {
                if (batch.Length > 2)
                {
                    throw new ValidationException("simulated batch failure");
                }

                if (batch.Contains(3))
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                }

                return Task.FromResult(batch.Select(static item => (long)item * 10).ToImmutableArray());
            },
            (_, _) => throw new Xunit.Sdk.XunitException("single-item fallback should not be used"),
            static (item, createdId) => EditOperationResult.Success(createdId, item.ToString(CultureInfo.InvariantCulture)),
            cts.Token);

        result.createdIds.Should().Equal([10L, 20L]);
        result.results.Should().HaveCount(2);
        result.results.Should().OnlyContain(static outcome => outcome.IsSuccess);
        result.results.Should().OnlyContain(static outcome => !outcome.IsCommitOutcomeUnknown);
    }

    [Fact]
    public async Task ExecuteAdaptiveNonTransactionalCreateBatchAsync_CancelledSingleRow_StopsTheRemainder()
    {
        using var cts = new CancellationTokenSource();
        var singleCreateAttempts = new List<int>();

        var result = await FeatureDataAccess.ExecuteAdaptiveNonTransactionalCreateBatchAsync(
            ImmutableArray.Create(1, 2, 3, 4),
            (_, _) => throw new ValidationException("simulated batch failure"),
            (item, ct) =>
            {
                singleCreateAttempts.Add(item);
                if (item == 2)
                {
                    cts.Cancel();
                    throw new OperationCanceledException(ct);
                }

                return Task.FromResult(((long?)item * 10, EditOperationResult.Success(
                    item * 10L,
                    item.ToString(CultureInfo.InvariantCulture))));
            },
            static (item, createdId) => EditOperationResult.Success(createdId, item.ToString(CultureInfo.InvariantCulture)),
            cts.Token);

        result.createdIds.Should().Equal([10L]);
        result.results.Should().ContainSingle().Which.IsSuccess.Should().BeTrue();
        singleCreateAttempts.Should().Equal([1, 2]);
    }

    [Fact]
    public void CancelledAutocommitOrderedResult_NamesCommittedRowsAndMarksTheTailUnknown()
    {
        var batch = FeatureEditBatch.Create(
            operations: ImmutableArray.Create(
                FeatureEditOperation.Create(Feature.Create(0, null)),
                FeatureEditOperation.Update(Feature.Create(7, null)),
                FeatureEditOperation.Delete(9)));

        var result = FeatureDataAccess.CancelledAutocommitOrderedResult(
            batch,
            firstUnrecordedIndex: 1,
            createdIds: ImmutableArray.Create(42L),
            createResults: ImmutableArray.Create(EditOperationResult.Success(42)),
            updateResults: ImmutableArray<EditOperationResult>.Empty,
            deleteResults: ImmutableArray<EditOperationResult>.Empty);

        result.WasRolledBack.Should().BeFalse();
        result.MayHaveCommitted.Should().BeTrue();
        result.CreatedCount.Should().Be(1);
        result.CreatedIds.Should().Equal([42L]);
        result.CreateResults.Should().ContainSingle().Which.ObjectId.Should().Be(42);
        result.UpdateResults.Should().ContainSingle();
        result.UpdateResults[0].IsSuccess.Should().BeFalse();
        result.UpdateResults[0].IsCommitOutcomeUnknown.Should().BeTrue();
        result.UpdateResults[0].ObjectId.Should().Be(7);
        result.UpdateResults[0].ErrorMessage.Should().Be("Edit cancelled.");
        result.DeleteResults.Should().ContainSingle();
        result.DeleteResults[0].IsCommitOutcomeUnknown.Should().BeTrue();
        result.DeleteResults[0].ObjectId.Should().Be(9);
    }

    private static PostgresException CreateConnectionDropException() =>
        new(
            messageText: "connection closed",
            severity: "ERROR",
            invariantSeverity: "ERROR",
            sqlState: "08006",
            detail: null,
            hint: null,
            position: 0,
            internalPosition: 0,
            internalQuery: null,
            where: null,
            schemaName: null,
            tableName: null,
            columnName: null,
            dataTypeName: null,
            constraintName: null,
            file: null,
            line: null,
            routine: null);

    [Fact]
    public async Task ExecuteAdaptiveNonTransactionalCreateBatchAsync_ConnectionDrop_DoesNotSplit()
    {
        var batchCalls = 0;
        var singleCalls = 0;
        var connectionDrop = CreateConnectionDropException();

        var act = () => FeatureDataAccess.ExecuteAdaptiveNonTransactionalCreateBatchAsync(
            ImmutableArray.Create(1, 2, 3, 4),
            (_, _) =>
            {
                batchCalls++;
                throw connectionDrop;
            },
            (_, _) =>
            {
                singleCalls++;
                throw new Xunit.Sdk.XunitException("unknown-outcome batch error must not bisect into single-row retries");
            },
            static (item, createdId) => EditOperationResult.Success(createdId, item.ToString(CultureInfo.InvariantCulture)),
            CancellationToken.None);

        await act.Should().ThrowAsync<PostgresException>();
        batchCalls.Should().Be(1);
        singleCalls.Should().Be(0);
    }

    [Fact]
    public async Task ExecuteAdaptiveNonTransactionalCreateBatchAsync_TimeoutError_DoesNotSplit()
    {
        var batchCalls = 0;
        var singleCalls = 0;

        var act = () => FeatureDataAccess.ExecuteAdaptiveNonTransactionalCreateBatchAsync(
            ImmutableArray.Create(1, 2, 3, 4),
            (_, _) =>
            {
                batchCalls++;
                throw new TimeoutException("acknowledgement timed out");
            },
            (_, _) =>
            {
                singleCalls++;
                throw new Xunit.Sdk.XunitException("timeout error must not bisect into single-row retries");
            },
            static (item, createdId) => EditOperationResult.Success(createdId, item.ToString(CultureInfo.InvariantCulture)),
            CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
        batchCalls.Should().Be(1);
        singleCalls.Should().Be(0);
    }

    [Fact]
    public async Task ExecuteAdaptiveNonTransactionalCreateBatchAsync_RightHalfUnknownOutcome_PreservesLeftPrefix()
    {
        var rightBatchCalls = 0;

        var act = () => FeatureDataAccess.ExecuteAdaptiveNonTransactionalCreateBatchAsync(
            ImmutableArray.Create(1, 2, 3, 4),
            (batch, _) =>
            {
                if (batch.Length > 2)
                {
                    throw new ValidationException("simulated mixed batch failure");
                }

                if (batch.Contains(3))
                {
                    rightBatchCalls++;
                    throw new TimeoutException("right half timed out");
                }

                return Task.FromResult(batch.Select(static item => (long)item * 10).ToImmutableArray());
            },
            (_, _) => throw new Xunit.Sdk.XunitException("unknown-outcome right half must not bisect into single-row retries"),
            static (item, createdId) => EditOperationResult.Success(createdId, item.ToString(CultureInfo.InvariantCulture)),
            CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<FeatureDataAccess.AdaptiveCreatePartialFailureException>()).Which;
        thrown.CreatedIds.Should().Equal([10L, 20L]);
        thrown.Results.Should().HaveCount(2);
        thrown.Results.Should().OnlyContain(static r => r.IsSuccess);
        thrown.InnerException.Should().BeOfType<TimeoutException>();
        rightBatchCalls.Should().Be(1);
    }

    [Fact]
    public void CanUseNonTransactionalCreateBatch_ReturnsFalseWhenAnyFeatureCreatesUnderOwnId()
    {
        var normal = Feature.Create(0, null, ImmutableDictionary<string, object?>.Empty);
        var ownId = Feature.Create(7001, null, ImmutableDictionary<string, object?>.Empty) with
        {
            CreateUnderOwnId = true,
        };

        FeatureDataAccess.CanUseNonTransactionalCreateBatch(
            transaction: null,
            [normal, normal],
            outboxActive: false,
            evidenceActive: false,
            replicaOrigin: null,
            writeCheck: null).Should().BeTrue();

        FeatureDataAccess.CanUseNonTransactionalCreateBatch(
            transaction: null,
            [normal, ownId],
            outboxActive: false,
            evidenceActive: false,
            replicaOrigin: null,
            writeCheck: null).Should().BeFalse();
    }
}
