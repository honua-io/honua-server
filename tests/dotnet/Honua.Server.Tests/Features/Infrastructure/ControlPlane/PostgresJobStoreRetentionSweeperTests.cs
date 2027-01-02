// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class PostgresJobStoreRetentionSweeperTests(DatabaseFixtureAdapter database) : IClassFixture<DatabaseFixtureAdapter>
{
    private const int SmallBatchSize = 2;

    [IntegrationTest]
    public async Task SweepAsync_MoreExpiredTerminalJobsThanOneBatch_DeletesThemAllAndKeepsUnexpiredAndActiveJobs()
    {
        await using var harness = await CreateHarnessAsync();
        var expiredTerminal = new List<string>();
        for (var index = 0; index < (SmallBatchSize * 2) + 1; index++)
        {
            expiredTerminal.Add(await CreateJobAsync(harness, ExecutionJobStatus.Succeeded, expired: true));
        }

        var unexpiredTerminal = await CreateJobAsync(harness, ExecutionJobStatus.Failed, expired: false);
        var expiredButQueued = await CreateJobAsync(harness, ExecutionJobStatus.Queued, expired: true);
        var expiredButRunning = await CreateJobAsync(harness, ExecutionJobStatus.Running, expired: true);

        var removed = await CreateSweeper(harness).SweepAsync(CancellationToken.None);

        removed.Jobs.Should().Be(expiredTerminal.Count);
        foreach (var operationId in expiredTerminal)
        {
            (await harness.JobStore.GetAsync(operationId)).Should().BeNull();
        }

        (await harness.JobStore.GetAsync(unexpiredTerminal)).Should().NotBeNull();
        (await harness.JobStore.GetAsync(expiredButQueued)).Should().NotBeNull("a job that is not terminal is never swept");
        (await harness.JobStore.GetAsync(expiredButRunning)).Should().NotBeNull("a job that is not terminal is never swept");
    }

    [IntegrationTest]
    public async Task SweepAsync_ExpiredLogStreams_DeletesEntriesOfFinishedJobsAndKeepsTheLogOfARunningJob()
    {
        await using var harness = await CreateHarnessAsync();
        var finishedJob = await CreateJobAsync(harness, ExecutionJobStatus.Succeeded, expired: false);
        var runningJob = await CreateJobAsync(harness, ExecutionJobStatus.Running, expired: false);
        var jobAlreadyGone = "log-without-job-" + Guid.NewGuid().ToString("N");
        foreach (var operationId in new[] { finishedJob, runningJob, jobAlreadyGone })
        {
            await harness.LogStore.AppendOnceAsync(operationId, "attempt1:started", Entry("started"));
            await ExpireAsync(harness, "execution_job_log_streams", "operation_id", operationId);
        }

        var removed = await CreateSweeper(harness).SweepAsync(CancellationToken.None);

        removed.LogStreams.Should().Be(2);
        (await LogRowCountAsync(harness, finishedJob)).Should().Be(0, "entries and event identities go with their stream");
        (await LogRowCountAsync(harness, jobAlreadyGone)).Should().Be(0);
        (await harness.LogStore.TailAsync(runningJob, 10)).Items.Should().ContainSingle("a log never expires while its job runs");
        (await harness.JobStore.GetAsync(finishedJob)).Should().NotBeNull("the job has its own retention");
    }

    [IntegrationTest]
    public async Task SweepAsync_ExpiredLeasesAndResultPackages_DeletesOnlyTheExpiredOnes()
    {
        await using var harness = await CreateHarnessAsync();
        var packages = CreateResultPackageStore(harness);
        await packages.SetAsync("expired-package", Package("expired-package"));
        await packages.SetAsync("kept-package", Package("kept-package"));
        await ExpireAsync(harness, "geoprocessing_result_packages", "job_id", "expired-package");
        (await harness.JobStore.TryAcquireLeaseAsync("expired-lease", "owner", TimeSpan.FromMinutes(5))).Should().BeTrue();
        (await harness.JobStore.TryAcquireLeaseAsync("held-lease", "owner", TimeSpan.FromMinutes(5))).Should().BeTrue();
        await ExpireAsync(harness, "leases", "lease_key", "expired-lease");

        var removed = await CreateSweeper(harness).SweepAsync(CancellationToken.None);

        removed.ResultPackages.Should().Be(1);
        removed.Leases.Should().Be(1);
        (await packages.GetAsync("kept-package")).Should().NotBeNull();
        (await RowCountAsync(harness, "geoprocessing_result_packages", "job_id", "expired-package")).Should().Be(0);
        (await RowCountAsync(harness, "leases", "lease_key", "held-lease")).Should().Be(1);
        (await RowCountAsync(harness, "leases", "lease_key", "expired-lease")).Should().Be(0);
    }

    [IntegrationTest]
    public async Task RunTickAsync_RetentionScheduledTick_DeletesExpiredTerminalJobsThroughTheSharedSweeper()
    {
        await using var harness = await CreateHarnessAsync();
        var expiredTerminal = await CreateJobAsync(harness, ExecutionJobStatus.Cancelled, expired: true);
        var expiredButRunning = await CreateJobAsync(harness, ExecutionJobStatus.Running, expired: true);
        var handler = new JobStoreRetentionScheduledTickHandler(
            CreateSweeper(harness),
            new SharedStateRetentionSweeper([], Options.Create(new JobStoreOptions())));

        handler.Kind.Should().Be(ScheduledTickKind.JobStoreRetention);
        await handler.RunTickAsync(CancellationToken.None);

        (await harness.JobStore.GetAsync(expiredTerminal)).Should().BeNull();
        (await harness.JobStore.GetAsync(expiredButRunning)).Should().NotBeNull("a job that is not terminal is never swept");
    }

    [IntegrationTest]
    public async Task RunTickAsync_SharedStateStoreFails_SweepsJobStoreAndRemainingStoresThenRethrows()
    {
        await using var harness = await CreateHarnessAsync();
        var expiredTerminal = await CreateJobAsync(harness, ExecutionJobStatus.Cancelled, expired: true);
        var failing = new SharedStateRetentionSweeperTests.FailingExpiredRowSweep(
            new InvalidOperationException("lock timeout"));
        var healthy = new SharedStateRetentionSweeperTests.CountingExpiredRowSweep([1]);
        using var logs = new ErrorLogCapture();
        var sharedState = new SharedStateRetentionSweeper(
            [failing, healthy],
            Options.Create(new JobStoreOptions { RetentionSweepBatchSize = SmallBatchSize }),
            logs.CreateLogger<SharedStateRetentionSweeper>());
        var handler = new JobStoreRetentionScheduledTickHandler(
            CreateSweeper(harness),
            sharedState,
            logs.CreateLogger<JobStoreRetentionScheduledTickHandler>());

        var act = () => handler.RunTickAsync(CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("lock timeout");
        (await harness.JobStore.GetAsync(expiredTerminal)).Should().BeNull();
        healthy.Calls.Should().Be(1);
        logs.Diagnostics.Should().Contain("Warning").And.Contain("FailingExpiredRowSweep");
    }

    [IntegrationTest]
    public async Task GetAsync_ResultPackagePastItsRetention_IsNotReturnedEvenBeforeTheSweepDeletesIt()
    {
        await using var harness = await CreateHarnessAsync();
        var packages = CreateResultPackageStore(harness);
        await packages.SetAsync("package", Package("package"));
        (await packages.GetAsync("package")).Should().NotBeNull();

        await ExpireAsync(harness, "geoprocessing_result_packages", "job_id", "package");

        (await packages.GetAsync("package")).Should().BeNull();
        (await RowCountAsync(harness, "geoprocessing_result_packages", "job_id", "package")).Should().Be(1);
    }

    private Task<PostgresJobSubstrateHarness> CreateHarnessAsync()
        => PostgresJobSubstrateHarness.CreateAsync(database, nameof(PostgresJobStoreRetentionSweeperTests));

    private static JobStoreRetentionSweeper CreateSweeper(PostgresJobSubstrateHarness harness)
        => new(harness.Database, Options.Create(new JobStoreOptions { RetentionSweepBatchSize = SmallBatchSize }));

    private static PostgresGeoprocessingResultPackageStore CreateResultPackageStore(PostgresJobSubstrateHarness harness)
    {
        var executorOptions = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        executorOptions.CurrentValue.Returns(new GeoprocessingExecutorOptions());
        return new PostgresGeoprocessingResultPackageStore(
            harness.Database, executorOptions, NullLogger<PostgresGeoprocessingResultPackageStore>.Instance);
    }

    private static async Task<string> CreateJobAsync(PostgresJobSubstrateHarness harness, ExecutionJobStatus status, bool expired)
    {
        var now = DateTimeOffset.UtcNow;
        var job = new ExecutionJobRecord
        {
            OperationId = $"retention-{status}-{Guid.NewGuid():N}",
            Status = status,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = LocalBatchComputeBackend.BackendId,
                WorkloadName = "retention-sweep"
            }
        };
        (await harness.JobStore.TryCreateAsync(job)).Should().BeTrue();
        if (expired)
        {
            await ExpireAsync(harness, ExecutionJobRow.TableName, "operation_id", job.OperationId);
        }

        return job.OperationId;
    }

    private static Task ExpireAsync(PostgresJobSubstrateHarness harness, string table, string keyColumn, string key)
        => harness.ExecuteAsync(
            $"UPDATE {harness.Database.Table(table)} SET expires_at = now() - interval '1 minute' WHERE {keyColumn} = @key",
            new NpgsqlParameter("key", key));

    private static Task<long> RowCountAsync(PostgresJobSubstrateHarness harness, string table, string keyColumn, string key)
        => harness.ScalarAsync<long>(
            $"SELECT count(*) FROM {harness.Database.Table(table)} WHERE {keyColumn} = @key",
            new NpgsqlParameter("key", key));

    private static async Task<long> LogRowCountAsync(PostgresJobSubstrateHarness harness, string operationId)
        => await RowCountAsync(harness, "execution_job_log_streams", "operation_id", operationId)
            + await RowCountAsync(harness, "execution_job_log_entries", "operation_id", operationId)
            + await RowCountAsync(harness, "execution_job_log_event_identities", "operation_id", operationId);

    private static AnalysisResultPackage Package(string id) => new()
    {
        ResultPackageId = id,
        Status = GeoprocessingWorkflowStatus.Completed,
        Summary = new ResultSummary { Title = id },
        Provenance = new ProvenanceRecord { Sources = [], ProcessDefinitions = [] }
    };

    private static ExecutionLogEntry Entry(string message) => new()
    {
        Timestamp = DateTimeOffset.UtcNow,
        Level = ExecutionLogLevel.Info,
        Message = message
    };
}

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class SharedStateRetentionSweeperTests
{
    [UnitTest]
    public async Task SweepAsync_FirstStoreThrows_LogsWarningAndSweepsRemainingStores()
    {
        var failing = new FailingExpiredRowSweep(new InvalidOperationException("lock timeout"));
        var healthy = new CountingExpiredRowSweep([2, 1]);
        using var logs = new ErrorLogCapture();
        var sweeper = new SharedStateRetentionSweeper(
            [failing, healthy],
            Options.Create(new JobStoreOptions { RetentionSweepBatchSize = 2 }),
            logs.CreateLogger<SharedStateRetentionSweeper>());

        var removed = await sweeper.SweepAsync(CancellationToken.None);

        removed.Should().Be(3);
        healthy.Calls.Should().Be(2);
        logs.Diagnostics.Should().Contain("Warning").And.Contain(nameof(FailingExpiredRowSweep));
    }

    [UnitTest]
    public async Task SweepAsync_CancellationRequested_PropagatesWithoutSweepingRemainingStores()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var cancelling = new FailingExpiredRowSweep(new OperationCanceledException(cts.Token));
        var healthy = new CountingExpiredRowSweep([1]);
        var sweeper = new SharedStateRetentionSweeper(
            [cancelling, healthy],
            Options.Create(new JobStoreOptions { RetentionSweepBatchSize = 2 }));

        var act = () => sweeper.SweepAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        healthy.Calls.Should().Be(0);
    }

    [UnitTest]
    public async Task SweepOnceAsync_JobStoreSweepFails_LogsWarningAndStillSweepsSharedState()
    {
        var failingJobSweeper = await CreateDisposedJobStoreSweeperAsync();
        var healthy = new CountingExpiredRowSweep([1]);
        var sharedState = new SharedStateRetentionSweeper(
            [healthy],
            Options.Create(new JobStoreOptions { RetentionSweepBatchSize = 2 }));
        using var logs = new ErrorLogCapture();
        using var service = new JobStoreRetentionSweepService(
            failingJobSweeper,
            sharedState,
            Options.Create(new JobStoreOptions()),
            logs.CreateLogger<JobStoreRetentionSweepService>());

        await service.SweepOnceAsync(CancellationToken.None);

        healthy.Calls.Should().Be(1);
        logs.Diagnostics.Should().Contain("Warning").And.Contain("Job store retention sweep failed");
    }

    [UnitTest]
    public async Task RunTickAsync_JobStoreSweepFails_LogsWarningSweepsSharedStateAndRethrows()
    {
        var failingJobSweeper = await CreateDisposedJobStoreSweeperAsync();
        var healthy = new CountingExpiredRowSweep([1]);
        var sharedState = new SharedStateRetentionSweeper(
            [healthy],
            Options.Create(new JobStoreOptions { RetentionSweepBatchSize = 2 }));
        using var logs = new ErrorLogCapture();
        var handler = new JobStoreRetentionScheduledTickHandler(
            failingJobSweeper,
            sharedState,
            logs.CreateLogger<JobStoreRetentionScheduledTickHandler>());

        var act = () => handler.RunTickAsync(CancellationToken.None);

        await act.Should().ThrowAsync<ObjectDisposedException>();
        healthy.Calls.Should().Be(1);
        logs.Diagnostics.Should().Contain("Warning").And.Contain("Job store retention sweep failed");
    }

    [UnitTest]
    public async Task RunTickAsync_JobStoreAndSharedStateStoreFail_SweepsRemainingStoresAndThrowsAggregateException()
    {
        var failingJobSweeper = await CreateDisposedJobStoreSweeperAsync();
        var lockTimeout = new InvalidOperationException("lock timeout");
        var failingStore = new FailingExpiredRowSweep(lockTimeout);
        var healthy = new CountingExpiredRowSweep([1]);
        using var logs = new ErrorLogCapture();
        var sharedState = new SharedStateRetentionSweeper(
            [failingStore, healthy],
            Options.Create(new JobStoreOptions { RetentionSweepBatchSize = 2 }),
            logs.CreateLogger<SharedStateRetentionSweeper>());
        var handler = new JobStoreRetentionScheduledTickHandler(
            failingJobSweeper,
            sharedState,
            logs.CreateLogger<JobStoreRetentionScheduledTickHandler>());

        var act = () => handler.RunTickAsync(CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<AggregateException>();
        thrown.Which.InnerExceptions.Should().ContainSingle(ex => ex is ObjectDisposedException);
        thrown.Which.InnerExceptions.Should().ContainSingle(ex => ReferenceEquals(ex, lockTimeout));
        healthy.Calls.Should().Be(1);
        logs.Diagnostics.Should().Contain("Job store retention sweep failed").And.Contain(nameof(FailingExpiredRowSweep));
    }

    private static async Task<JobStoreRetentionSweeper> CreateDisposedJobStoreSweeperAsync()
    {
        var disposedDataSource = NpgsqlDataSource.Create("Host=localhost;Database=unused");
        await disposedDataSource.DisposeAsync();
        return new JobStoreRetentionSweeper(
            new JobStoreDatabase(disposedDataSource),
            Options.Create(new JobStoreOptions()));
    }

    internal sealed class FailingExpiredRowSweep(Exception exception) : IExpiredRowSweep
    {
        public Task<int> DeleteExpiredAsync(int batchSize, CancellationToken cancellationToken)
            => Task.FromException<int>(exception);
    }

    internal sealed class CountingExpiredRowSweep(int[] batches) : IExpiredRowSweep
    {
        private int _index;

        public int Calls { get; private set; }

        public Task<int> DeleteExpiredAsync(int batchSize, CancellationToken cancellationToken)
        {
            Calls++;
            var deleted = _index < batches.Length ? batches[_index++] : 0;
            return Task.FromResult(deleted);
        }
    }
}
