// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class ExecutionJobReconcilerTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ReconcileAwsBatchRasterJob_TracksResourcesTransitionsCostAndRemainsIdempotent()
    {
        var recorded = new List<(string Name, double Value, Dictionary<string, object?> Tags)>();
        using var listener = CaptureBatchMetrics(recorded);
        var (store, reconciler, job) = CreateRasterBatchReconciler(
            CreateSuccessfulLifecycleBatchClient("aws-batch-raster-1"),
            CreateNativeRasterBatchJob("raster-batch-1", pricingModel: "spot"));

        await reconciler.ReconcileExecutionJobAsync(job.OperationId);
        var afterSubmit = RasterExecutionTelemetryJson.Deserialize((await store.GetAsync(job.OperationId))!.RasterExecutionJson!);
        afterSubmit.Placement.Should().Be(RasterExecutionPlacement.Batch);
        afterSubmit.Batch!.RequestedVcpus.Should().Be(4d);
        afterSubmit.Batch.RequestedMemoryBytes.Should().Be(8192L * 1024 * 1024);
        afterSubmit.Batch.RequestedScratchBytes.Should().Be(100L * 1024 * 1024 * 1024);
        afterSubmit.Batch.Status.Should().Be(RasterBatchJobStatus.Submitted);
        afterSubmit.Batch.EstimatedCost.Should().BeNull();

        for (var i = 0; i < 4; i++)
        {
            await reconciler.ReconcileExecutionJobAsync(job.OperationId);
        }

        var finalRecord = (await store.GetAsync(job.OperationId))!;
        finalRecord.Status.Should().Be(ExecutionJobStatus.Succeeded);
        var finalSummary = RasterExecutionTelemetryJson.Deserialize(finalRecord.RasterExecutionJson!);
        finalSummary.Batch!.Status.Should().Be(RasterBatchJobStatus.Succeeded);
        finalSummary.Batch.PricingModel.Should().Be(RasterBatchPricingModel.Spot);
        finalSummary.Batch.ObservedRunSeconds.Should().Be(600d);
        finalSummary.Batch.EstimatedCost.Should().BeGreaterThan(0m);
        finalSummary.Batch.PricedAt.Should().NotBeNull();

        AssertSinglePricedEventWithoutRawIdLeak(recorded, "aws-batch-raster-1");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ReconcileAwsBatchRasterJob_MergesBatchCostOntoWorkerWrittenSummaryWithoutClobberingActuals()
    {
        var batchClient = Substitute.For<IAwsBatchJobClient>();
        batchClient.DescribeJobAsync("aws-batch-worker-1", Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AwsBatchJobState { JobId = "aws-batch-worker-1", Status = "SUCCEEDED", AttemptCount = 1, ObservedRunSeconds = 300d });

        var job = CreateNativeRasterBatchJob("raster-batch-worker-merge") with
        {
            Status = ExecutionJobStatus.Running,
            AttemptCount = 1,
            ProviderOperationId = "aws-batch-worker-1",
            RasterExecutionJson = RasterExecutionTelemetryJson.Serialize(CreateWorkerWrittenBatchSummary()),
        };
        var (store, reconciler, _) = CreateRasterBatchReconciler(batchClient, job);

        await reconciler.ReconcileExecutionJobAsync(job.OperationId);

        var merged = RasterExecutionTelemetryJson.Deserialize((await store.GetAsync(job.OperationId))!.RasterExecutionJson!);
        merged.WorkerVersion.Should().Be("2.4.1");
        merged.Estimate.SourceCount.Should().Be(2);
        merged.Actual.OutputBytes.Should().Be(4_096_000);
        merged.Batch.Should().NotBeNull();
        merged.Batch!.RequestedVcpus.Should().Be(4d);
        merged.Batch.Status.Should().Be(RasterBatchJobStatus.Succeeded);
        merged.Batch.EstimatedCost.Should().BeGreaterThan(0m);
    }

    private static IAwsBatchJobClient CreateSuccessfulLifecycleBatchClient(string batchJobId)
    {
        var batchClient = Substitute.For<IAwsBatchJobClient>();
        batchClient.SubmitJobAsync(
                Arg.Any<AwsBatchJobSubmission>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AwsBatchSubmitResult
            {
                JobId = batchJobId,
                JobArn = $"arn:aws:batch:us-west-2:123456789012:job/{batchJobId}",
                JobName = "raster-batch-1-a0",
            });
        batchClient.DescribeJobAsync(batchJobId, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(
                new AwsBatchJobState { JobId = batchJobId, Status = "RUNNING", AttemptCount = 1 },
                new AwsBatchJobState { JobId = batchJobId, Status = "RUNNING", AttemptCount = 1 },
                new AwsBatchJobState { JobId = batchJobId, Status = "SUCCEEDED", AttemptCount = 1, ObservedRunSeconds = 600d });
        return batchClient;
    }

    private static (InMemoryExecutionJobStore Store, ExecutionJobReconciler Reconciler, ExecutionJobRecord Job)
        CreateRasterBatchReconciler(IAwsBatchJobClient batchClient, ExecutionJobRecord job)
    {
        var backend = new AwsBatchComputeBackend(
            batchClient,
            Options.Create(new AwsBatchExecutionOptions()),
            NullLogger<AwsBatchComputeBackend>.Instance);
        var store = new InMemoryExecutionJobStore(job);
        var reconciler = new ExecutionJobReconciler(
            store, [backend], new InMemoryProgressStore(), NullLogger<ExecutionJobReconciler>.Instance);
        return (store, reconciler, job);
    }

    private static void AssertSinglePricedEventWithoutRawIdLeak(
        List<(string Name, double Value, Dictionary<string, object?> Tags)> recorded,
        string forbiddenRawId)
    {
        var costEvents = recorded.Where(static e => e.Name == RasterExecutionTelemetry.Metrics.BatchEstimatedCost && e.Value > 0d).ToList();
        costEvents.Should().ContainSingle("repeated polls and terminal re-reconciles must never double-count cost");
        recorded.Should().OnlyContain(e =>
            e.Tags.Keys.All(RasterExecutionTelemetry.IsAllowedMetricDimension)
            && !e.Tags.Values.Any(v => v != null && v.ToString()!.Contains(forbiddenRawId, StringComparison.Ordinal)));
    }

    private static RasterExecutionTelemetrySummary CreateWorkerWrittenBatchSummary() => new()
    {
        Placement = RasterExecutionPlacement.Batch,
        BackendFamily = RasterTelemetryBackendFamily.AwsBatch,
        WorkerVersion = "2.4.1",
        InputResidencies = [RasterInputResidency.ObjectStore],
        Admission = RasterTelemetryAdmissionClass.Accepted,
        Outcome = RasterTelemetryOutcome.Succeeded,
        ReasonCode = "ok",
        Estimate = new RasterExecutionEstimateSummary { SourceCount = 2, InputCells = 1_000_000, UsesMeasuredInput = false },
        Actual = new RasterExecutionActualSummary { InputCells = 1_000_000, OutputBytes = 4_096_000, RunSeconds = 290d },
    };

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ReconcileAwsBatchRasterJob_FailedRetryableAttemptRecordsAttemptCostAndClearsStaleSummary()
    {
        var recorded = new List<(string Name, double Value, Dictionary<string, object?> Tags)>();
        using var listener = CaptureBatchMetrics(recorded);

        var batchClient = Substitute.For<IAwsBatchJobClient>();
        batchClient.DescribeJobAsync("aws-batch-retry-1", Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AwsBatchJobState
            {
                JobId = "aws-batch-retry-1",
                Status = "FAILED",
                StatusReason = "Host EC2 instance terminated",
                AttemptCount = 1,
                ObservedRunSeconds = 240d,
            });
        var backend = new AwsBatchComputeBackend(
            batchClient,
            Options.Create(new AwsBatchExecutionOptions()),
            NullLogger<AwsBatchComputeBackend>.Instance);

        var job = CreateNativeRasterBatchJob("raster-batch-retry") with
        {
            Status = ExecutionJobStatus.Running,
            AttemptCount = 1,
            ProviderOperationId = "aws-batch-retry-1",
            RetryPolicy = new JobRetryPolicy { MaxAttempts = 3, BaseDelay = TimeSpan.FromSeconds(5), MaxDelay = TimeSpan.FromMinutes(1) },
        };
        var store = new InMemoryExecutionJobStore(job);
        var reconciler = new ExecutionJobReconciler(
            store, [backend], new InMemoryProgressStore(), NullLogger<ExecutionJobReconciler>.Instance);

        await reconciler.ReconcileExecutionJobAsync(job.OperationId);

        var requeued = (await store.GetAsync(job.OperationId))!;
        requeued.Status.Should().Be(ExecutionJobStatus.Queued);
        requeued.RasterExecutionJson.Should().BeNull("a requeued job clears the failed attempt summary");
        recorded.Where(static e => e.Name == RasterExecutionTelemetry.Metrics.BatchEstimatedCost && e.Value > 0d)
            .Should().ContainSingle("the failed Batch attempt still consumed billable compute");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void PreserveBatchOnWorkerSummary_RetainsServerRequestedResourcesWithoutPrematurePricing()
    {
        var existing = RasterBatchSummaryMerger.Merge(
            existingRasterExecutionJson: null,
            ExecutionJobStatus.Queued,
            new RasterBatchCostMetadata
            {
                RequestedVcpus = 4d,
                RequestedMemoryBytes = 8L * 1024 * 1024 * 1024,
                AttemptCount = 1,
                Status = RasterBatchJobStatus.Submitted,
                PricingModel = RasterBatchPricingModel.OnDemand,
                CurrencyCode = "USD",
                PricingVersion = RasterBatchPricingSchedule.DefaultPricingVersion,
            });
        var workerSummary = CreateWorkerWrittenBatchSummary() with
        {
            WorkerVersion = "2.5.0",
            Actual = new RasterExecutionActualSummary { RunSeconds = 180d },
        };

        var preserved = RasterExecutionTelemetryJson.Deserialize(
            RasterBatchSummaryMerger.PreserveBatchOnWorkerSummary(existing, workerSummary));

        preserved.WorkerVersion.Should().Be("2.5.0");
        preserved.Batch.Should().NotBeNull();
        preserved.Batch!.RequestedVcpus.Should().Be(4d);
        preserved.Batch.Status.Should().Be(RasterBatchJobStatus.Submitted);
        preserved.Batch.ObservedRunSeconds.Should().Be(180d);
        preserved.Batch.EstimatedCost.Should().BeNull();
        preserved.Batch.PricedAt.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Merge_SubmittedThenFailedObservation_UpdatesOutcomeReasonCodeAndFailureClass()
    {
        var submitted = new RasterBatchCostMetadata
        {
            RequestedVcpus = 4d,
            RequestedMemoryBytes = 8L * 1024 * 1024 * 1024,
            AttemptCount = 1,
            Status = RasterBatchJobStatus.Submitted,
            PricingModel = RasterBatchPricingModel.OnDemand,
        };
        var initialJson = RasterBatchSummaryMerger.Merge(null, ExecutionJobStatus.Queued, submitted);
        var initialSummary = RasterExecutionTelemetryJson.Deserialize(initialJson!);
        initialSummary.Outcome.Should().NotBe(RasterTelemetryOutcome.Succeeded);

        var failedJson = RasterBatchSummaryMerger.Merge(
            initialJson,
            ExecutionJobStatus.Failed,
            submitted with { Status = RasterBatchJobStatus.Failed });
        var failedSummary = RasterExecutionTelemetryJson.Deserialize(failedJson!);

        failedSummary.Outcome.Should().Be(RasterTelemetryOutcome.Failed);
        failedSummary.ReasonCode.Should().Be("batch-failed");
        failedSummary.FailureClass.Should().Be(RasterTelemetryFailureClass.Other);
        failedSummary.Batch!.Status.Should().Be(RasterBatchJobStatus.Failed);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ReconcileAwsBatchRasterJob_WorkerSummaryBeforeTerminalPoll_UsesConfiguredPricingAndEmitsMetricsOnce()
    {
        var recorded = new List<(string Name, double Value, Dictionary<string, object?> Tags)>();
        using var listener = CaptureBatchMetrics(recorded);
        var options = CreateCustomPricingBatchOptions();
        var (store, reconciler, job) = CreateCustomPricingBatchReconciler("aws-batch-worker-first", options);

        await reconciler.ReconcileExecutionJobAsync(job.OperationId);
        var submitted = (await store.GetAsync(job.OperationId))!;
        var withWorkerSummary = submitted with
        {
            RasterExecutionJson = RasterBatchSummaryMerger.PreserveBatchOnWorkerSummary(
                submitted.RasterExecutionJson,
                CreateWorkerWrittenBatchSummary() with { Actual = new RasterExecutionActualSummary { OutputBytes = 8_192_000, RunSeconds = 3600d } }),
        };
        (await store.TrySetAsync(withWorkerSummary)).Should().BeTrue();

        await reconciler.ReconcileExecutionJobAsync(job.OperationId);
        await reconciler.ReconcileExecutionJobAsync(job.OperationId);

        var finalSummary = RasterExecutionTelemetryJson.Deserialize((await store.GetAsync(job.OperationId))!.RasterExecutionJson!);
        var expectedCost = ComputeExpectedCustomBatchCost(options);
        finalSummary.WorkerVersion.Should().Be("2.4.1");
        finalSummary.Actual.OutputBytes.Should().Be(8_192_000);
        finalSummary.Batch!.Status.Should().Be(RasterBatchJobStatus.Succeeded);
        finalSummary.Batch.PricingVersion.Should().Be("custom-v2");
        finalSummary.Batch.EstimatedCost.Should().Be(expectedCost);
        AssertSingleConfiguredCostAndSucceededTransition(recorded, expectedCost);
    }

    private static AwsBatchExecutionOptions CreateCustomPricingBatchOptions() => new()
    {
        Pricing = new AwsBatchPricingOptions
        {
            PricingVersion = "custom-v2",
            VcpuHourRate = 0.25m,
            MemoryGibHourRate = 0.05m,
            EphemeralStorageGibHourRate = 0.001m,
            FreeEphemeralStorageGib = 20m,
        },
    };

    private static (InMemoryExecutionJobStore Store, ExecutionJobReconciler Reconciler, ExecutionJobRecord Job)
        CreateCustomPricingBatchReconciler(string batchJobId, AwsBatchExecutionOptions options)
    {
        var batchClient = Substitute.For<IAwsBatchJobClient>();
        batchClient.SubmitJobAsync(
                Arg.Any<AwsBatchJobSubmission>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AwsBatchSubmitResult { JobId = batchJobId, JobArn = $"arn:aws:batch:us-west-2:123456789012:job/{batchJobId}", JobName = "worker-first-a0" });
        batchClient.DescribeJobAsync(batchJobId, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new AwsBatchJobState { JobId = batchJobId, Status = "SUCCEEDED", AttemptCount = 1, ObservedRunSeconds = null });

        var backend = new AwsBatchComputeBackend(batchClient, Options.Create(options), NullLogger<AwsBatchComputeBackend>.Instance);
        var job = CreateNativeRasterBatchJob("raster-batch-worker-first", pricingModel: "on-demand");
        var store = new InMemoryExecutionJobStore(job);
        var reconciler = new ExecutionJobReconciler(store, [backend], new InMemoryProgressStore(), NullLogger<ExecutionJobReconciler>.Instance);
        return (store, reconciler, job);
    }

    private static decimal ComputeExpectedCustomBatchCost(AwsBatchExecutionOptions options)
    {
        var priced = RasterBatchCostEstimator.ApplyCostEstimate(
            new RasterBatchCostMetadata
            {
                RequestedVcpus = 4d,
                RequestedMemoryBytes = 8192L * 1024 * 1024,
                RequestedScratchBytes = 100L * 1024 * 1024 * 1024,
                ObservedRunSeconds = 3600d,
                PricingModel = RasterBatchPricingModel.OnDemand,
            },
            options.Pricing.ToSchedule(),
            new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.Zero));
        return priced.EstimatedCost!.Value;
    }

    private static void AssertSingleConfiguredCostAndSucceededTransition(
        List<(string Name, double Value, Dictionary<string, object?> Tags)> recorded,
        decimal expectedCost)
    {
        recorded.Where(static e => e.Name == RasterExecutionTelemetry.Metrics.BatchEstimatedCost && e.Value > 0d)
            .Should().ContainSingle("worker pre-exit summary must not suppress server spend emission")
            .Which.Value.Should().BeApproximately((double)expectedCost, 1e-6);
        recorded.Where(static e =>
                e.Name == RasterExecutionTelemetry.Metrics.BatchStatusTransitions
                && Equals(e.Tags.GetValueOrDefault(RasterExecutionTelemetry.Dimensions.BatchStatus), "succeeded"))
            .Should().ContainSingle("terminal Batch transition must emit once when reconciler observes completion");
    }

    private static ExecutionJobRecord CreateNativeRasterBatchJob(string operationId, string? pricingModel = null)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [AwsBatchParameterKeys.JobDefinitionArn] = "arn:aws:batch:us-west-2:123456789012:job-definition/raster-native:1",
            [AwsBatchParameterKeys.JobQueueArn] = "arn:aws:batch:us-west-2:123456789012:job-queue/raster-batch",
            [AwsBatchParameterKeys.Region] = "us-west-2",
            [AwsBatchParameterKeys.Vcpus] = "4",
            [AwsBatchParameterKeys.MemoryMib] = "8192",
            [AwsBatchParameterKeys.EphemeralGib] = "100",
        };
        if (pricingModel is not null)
        {
            parameters[AwsBatchParameterKeys.PricingModel] = pricingModel;
        }

        return CreateJobRecord(operationId, ExecutionJobStatus.Queued, AwsBatchComputeBackend.AdapterBackendName, BatchComputeTargetKind.AwsBatch) with
        {
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = AwsBatchComputeBackend.AdapterBackendName,
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "raster.clip",
                RuntimeProfile = RuntimeProfiles.Native,
                Parameters = parameters,
            },
        };
    }

    private static MeterListener CaptureBatchMetrics(
        List<(string Name, double Value, Dictionary<string, object?> Tags)> recorded)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, active) =>
            {
                if (instrument.Meter.Name == RasterExecutionMetrics.MeterName
                    && instrument.Name.StartsWith("raster.batch.", StringComparison.Ordinal))
                {
                    active.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<double>((inst, value, tags, _) =>
            recorded.Add((inst.Name, value, tags.ToArray().ToDictionary(static t => t.Key, static t => t.Value))));
        listener.SetMeasurementEventCallback<long>((inst, value, tags, _) =>
            recorded.Add((inst.Name, value, tags.ToArray().ToDictionary(static t => t.Key, static t => t.Value))));
        listener.Start();
        return listener;
    }
}
