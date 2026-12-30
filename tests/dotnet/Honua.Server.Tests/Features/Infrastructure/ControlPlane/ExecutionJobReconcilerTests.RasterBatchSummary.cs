// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class ExecutionJobReconcilerTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Merge_SubmittedThenTerminalWithoutBatchTelemetry_UpdatesServerSummaryAndKeepsNonRasterNull()
    {
        var submittedJson = CreateSubmittedServerRasterSummaryJson();

        var failed = RasterExecutionTelemetryJson.Deserialize(
            RasterBatchSummaryMerger.Merge(submittedJson, ExecutionJobStatus.Failed, batchTelemetry: null)!);
        failed.Outcome.Should().Be(RasterTelemetryOutcome.Failed);
        failed.ReasonCode.Should().Be("batch-failed");
        failed.FailureClass.Should().Be(RasterTelemetryFailureClass.Other);
        failed.Batch!.Status.Should().Be(RasterBatchJobStatus.Submitted);

        var cancelled = RasterExecutionTelemetryJson.Deserialize(
            RasterBatchSummaryMerger.Merge(submittedJson, ExecutionJobStatus.Cancelled, batchTelemetry: null)!);
        cancelled.Outcome.Should().Be(RasterTelemetryOutcome.Cancelled);
        cancelled.ReasonCode.Should().Be("batch-cancelled");
        cancelled.FailureClass.Should().BeNull();
        cancelled.Batch!.Status.Should().Be(RasterBatchJobStatus.Submitted);

        RasterBatchSummaryMerger.Merge(submittedJson, ExecutionJobStatus.Running, batchTelemetry: null)
            .Should().Be(submittedJson);
        RasterBatchSummaryMerger.Merge(existingRasterExecutionJson: null, ExecutionJobStatus.Failed, batchTelemetry: null)
            .Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Merge_CancelledJobWithFailedBatchStatus_DoesNotSetFailureClass()
    {
        var submittedJson = CreateSubmittedServerRasterSummaryJson();
        var failedBatch = new RasterBatchCostMetadata
        {
            RequestedVcpus = 4d,
            AttemptCount = 1,
            Status = RasterBatchJobStatus.Failed,
            PricingModel = RasterBatchPricingModel.OnDemand,
        };

        var merged = RasterExecutionTelemetryJson.Deserialize(
            RasterBatchSummaryMerger.Merge(submittedJson, ExecutionJobStatus.Cancelled, failedBatch)!);

        merged.Outcome.Should().Be(RasterTelemetryOutcome.Cancelled);
        merged.ReasonCode.Should().Be("batch-cancelled");
        merged.FailureClass.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Merge_WorkerWrittenSummary_PreservesOutcomeReasonCodeAndFailureClassAcrossLaterObservations()
    {
        var workerSummary = CreateWorkerWrittenBatchSummary() with
        {
            Outcome = RasterTelemetryOutcome.Failed,
            ReasonCode = "oom-killed",
            FailureClass = RasterTelemetryFailureClass.MemoryCapacity,
        };
        var workerJson = RasterExecutionTelemetryJson.Serialize(workerSummary);
        var laterBatch = new RasterBatchCostMetadata
        {
            RequestedVcpus = 4d,
            AttemptCount = 1,
            Status = RasterBatchJobStatus.Failed,
            PricingModel = RasterBatchPricingModel.OnDemand,
        };

        var mergedWithBatch = RasterExecutionTelemetryJson.Deserialize(
            RasterBatchSummaryMerger.Merge(workerJson, ExecutionJobStatus.Cancelled, laterBatch)!);
        mergedWithBatch.Outcome.Should().Be(RasterTelemetryOutcome.Failed);
        mergedWithBatch.ReasonCode.Should().Be("oom-killed");
        mergedWithBatch.FailureClass.Should().Be(RasterTelemetryFailureClass.MemoryCapacity);
        mergedWithBatch.Batch!.Status.Should().Be(RasterBatchJobStatus.Failed);

        var mergedWithoutBatch = RasterExecutionTelemetryJson.Deserialize(
            RasterBatchSummaryMerger.Merge(workerJson, ExecutionJobStatus.Cancelled, batchTelemetry: null)!);
        mergedWithoutBatch.Outcome.Should().Be(RasterTelemetryOutcome.Failed);
        mergedWithoutBatch.ReasonCode.Should().Be("oom-killed");
        mergedWithoutBatch.FailureClass.Should().Be(RasterTelemetryFailureClass.MemoryCapacity);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task TryApplyBackendCancelAsync_TerminalBatchCancelObservation_UpdatesSummaryAndRecordsMetrics()
    {
        var recorded = new List<(string Name, double Value, Dictionary<string, object?> Tags)>();
        using var listener = CaptureBatchMetrics(recorded);

        var job = CreateRunningRasterBatchJobWithSubmittedSummary("raster-batch-cancel-terminal", "aws-batch-cancel-1");
        var store = new InMemoryExecutionJobStore(job);
        var observation = new BatchComputeObservation
        {
            Status = ExecutionJobStatus.Cancelled,
            ProviderOperationId = "aws-batch-cancel-1",
            Message = "Cancelled by operator",
            BatchTelemetry = CreatePricedCancelledBatchTelemetry(0.05m),
        };

        var result = await ExecutionJobCancellationHelper.TryApplyBackendCancelAsync(store, (job, observation));

        result.Outcome.Should().Be(BackendCancelApplyOutcome.Applied);
        var persisted = (await store.GetAsync(job.OperationId))!;
        persisted.Status.Should().Be(ExecutionJobStatus.Cancelled);
        var summary = RasterExecutionTelemetryJson.Deserialize(persisted.RasterExecutionJson!);
        summary.Outcome.Should().Be(RasterTelemetryOutcome.Cancelled);
        summary.ReasonCode.Should().Be("batch-cancelled");
        summary.FailureClass.Should().BeNull();
        summary.Batch!.Status.Should().Be(RasterBatchJobStatus.Cancelled);
        summary.Batch.EstimatedCost.Should().Be(0.05m);

        recorded.Where(static e =>
                e.Name == RasterExecutionTelemetry.Metrics.BatchStatusTransitions
                && Equals(e.Tags.GetValueOrDefault(RasterExecutionTelemetry.Dimensions.BatchStatus), "cancelled"))
            .Should().ContainSingle();
        recorded.Where(static e => e.Name == RasterExecutionTelemetry.Metrics.BatchEstimatedCost && e.Value > 0d)
            .Should().ContainSingle()
            .Which.Value.Should().BeApproximately(0.05d, 1e-6);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MergeBackendCancelObservation_BatchTelemetryOnlyChange_ReturnsUpdatedRecord()
    {
        var now = new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);
        var job = CreateRunningRasterBatchJobWithSubmittedSummary("raster-batch-cancel-batch-only", "aws-batch-cancel-2") with
        {
            CancellationRequestedAt = now.AddSeconds(-5),
        };
        var observation = new BatchComputeObservation
        {
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = "aws-batch-cancel-2",
            BatchTelemetry = new RasterBatchCostMetadata
            {
                RequestedVcpus = 4d,
                AttemptCount = 1,
                Status = RasterBatchJobStatus.Running,
                PricingModel = RasterBatchPricingModel.OnDemand,
            },
        };

        var merged = ExecutionJobCancellationHelper.MergeBackendCancelObservation(job, observation, now);

        ReferenceEquals(merged, job).Should().BeFalse();
        var summary = RasterExecutionTelemetryJson.Deserialize(merged.RasterExecutionJson!);
        summary.Batch!.Status.Should().Be(RasterBatchJobStatus.Running);
        summary.ReasonCode.Should().Be("batch-running");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ReconcileAwsBatchRasterJob_MissingBackend_UpdatesSubmittedSummaryToFailed()
    {
        var job = CreateRunningRasterBatchJobWithSubmittedSummary("raster-batch-missing-backend", "aws-batch-missing-1");
        var store = new InMemoryExecutionJobStore(job);
        var reconciler = new ExecutionJobReconciler(
            store, [], new InMemoryProgressStore(), NullLogger<ExecutionJobReconciler>.Instance);

        await reconciler.ReconcileExecutionJobAsync(job.OperationId);

        var persisted = (await store.GetAsync(job.OperationId))!;
        persisted.Status.Should().Be(ExecutionJobStatus.Failed);
        var summary = RasterExecutionTelemetryJson.Deserialize(persisted.RasterExecutionJson!);
        summary.Outcome.Should().Be(RasterTelemetryOutcome.Failed);
        summary.ReasonCode.Should().Be("batch-failed");
        summary.FailureClass.Should().Be(RasterTelemetryFailureClass.Other);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ReconcileAwsBatchRasterJob_UnhandledObserveError_UpdatesSubmittedSummaryToFailed()
    {
        var job = CreateRunningRasterBatchJobWithSubmittedSummary("raster-batch-observe-error", "aws-batch-error-1");
        var failingBackend = Substitute.For<IBatchComputeBackend>();
        failingBackend.BackendName.Returns(AwsBatchComputeBackend.AdapterBackendName);
        failingBackend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        failingBackend.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new BatchComputeBackendCapabilities { SupportsCancellation = true, SupportsRetry = false });
        failingBackend.ObserveAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<BatchComputeObservation>>(_ => throw new InvalidOperationException("unexpected schema"));
        failingBackend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Cancelled,
                ProviderOperationId = "aws-batch-error-1",
            });

        var store = new InMemoryExecutionJobStore(job);
        var reconciler = new ExecutionJobReconciler(
            store, [failingBackend], new InMemoryProgressStore(), NullLogger<ExecutionJobReconciler>.Instance);

        var act = () => reconciler.ReconcileExecutionJobAsync(job.OperationId);
        await act.Should().ThrowAsync<InvalidOperationException>();

        var persisted = (await store.GetAsync(job.OperationId))!;
        persisted.Status.Should().Be(ExecutionJobStatus.Failed);
        var summary = RasterExecutionTelemetryJson.Deserialize(persisted.RasterExecutionJson!);
        summary.Outcome.Should().Be(RasterTelemetryOutcome.Failed);
        summary.ReasonCode.Should().Be("batch-failed");
        summary.FailureClass.Should().Be(RasterTelemetryFailureClass.Other);
    }

    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData(ExecutionJobCancellationHelper.LicenseExpiredError)]
    [InlineData(ExecutionJobCancellationHelper.TimeoutErrorPrefix + "00:10:00.")]
    public void SettleTerminal_CancelRequestedByPolicy_ReportsSubmittedSummaryAsFailed(string policyError)
    {
        var job = CreateRunningRasterBatchJobWithSubmittedSummary("raster-batch-policy", "aws-batch-policy-1") with
        {
            ErrorMessage = policyError,
        };

        var settled = ExecutionJobCancellationHelper.SettleTerminal(
            job, job with { Status = ExecutionJobStatus.Cancelled });

        settled.Status.Should().Be(ExecutionJobStatus.Failed);
        AssertSettledSummary(settled, RasterTelemetryOutcome.Failed);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ReconcileAwsBatchRasterJob_LicenseExpired_UpdatesSubmittedSummaryToFailed()
    {
        using var expiry = new CancellationTokenSource();
        await expiry.CancelAsync();
        var policy = Substitute.For<ILicenseOperationPolicy>();
        policy.OperationCancellation.Returns(expiry.Token);
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns(AwsBatchComputeBackend.AdapterBackendName);
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation { Status = ExecutionJobStatus.Cancelled });
        var job = CreateRunningRasterBatchJobWithSubmittedSummary("raster-batch-license", "aws-batch-license-1");
        var store = new InMemoryExecutionJobStore(job);
        var reconciler = new ExecutionJobReconciler(
            store, [backend], new InMemoryProgressStore(), NullLogger<ExecutionJobReconciler>.Instance, policy);

        await reconciler.ReconcileExecutionJobAsync(job.OperationId);

        var persisted = (await store.GetAsync(job.OperationId))!;
        persisted.ErrorMessage.Should().Be(ExecutionJobCancellationHelper.LicenseExpiredError);
        AssertSettledSummary(persisted, RasterTelemetryOutcome.Failed);
    }

    internal static void AssertSettledSummary(ExecutionJobRecord job, RasterTelemetryOutcome outcome)
    {
        var summary = RasterExecutionTelemetryJson.Deserialize(job.RasterExecutionJson!);
        summary.Outcome.Should().Be(outcome);
        summary.ReasonCode.Should().Be("batch-" + job.Status.ToString().ToLowerInvariant());
        summary.FailureClass.Should().Be(
            outcome == RasterTelemetryOutcome.Failed ? RasterTelemetryFailureClass.Other : null);
    }

    private static ExecutionJobRecord CreateRunningRasterBatchJobWithSubmittedSummary(
        string operationId,
        string providerOperationId)
        => CreateNativeRasterBatchJob(operationId) with
        {
            Status = ExecutionJobStatus.Running,
            AttemptCount = 1,
            ProviderOperationId = providerOperationId,
            RasterExecutionJson = CreateSubmittedServerRasterSummaryJson(),
        };

    private static RasterBatchCostMetadata CreatePricedCancelledBatchTelemetry(decimal estimatedCost) => new()
    {
        RequestedVcpus = 4d,
        RequestedMemoryBytes = 8L * 1024 * 1024 * 1024,
        AttemptCount = 1,
        Status = RasterBatchJobStatus.Cancelled,
        PricingModel = RasterBatchPricingModel.OnDemand,
        ObservedRunSeconds = 120d,
        EstimatedCost = estimatedCost,
        CurrencyCode = "USD",
        PricingVersion = RasterBatchPricingSchedule.DefaultPricingVersion,
        PricedAt = new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero),
    };

    internal static string CreateSubmittedServerRasterSummaryJson()
        => RasterBatchSummaryMerger.Merge(
            existingRasterExecutionJson: null,
            ExecutionJobStatus.Queued,
            new RasterBatchCostMetadata
            {
                RequestedVcpus = 4d,
                RequestedMemoryBytes = 8L * 1024 * 1024 * 1024,
                AttemptCount = 1,
                Status = RasterBatchJobStatus.Submitted,
                PricingModel = RasterBatchPricingModel.OnDemand,
            })!;
}
