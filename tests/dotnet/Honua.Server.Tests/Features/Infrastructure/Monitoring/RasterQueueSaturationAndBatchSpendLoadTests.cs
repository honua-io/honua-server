// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

// Demonstrates the queue-saturation and AWS Batch spend dashboard signals under concurrent raster
// load and verifies that Prometheus /metrics exports them under their contract series names without
// leaking job IDs, ARNs, queues, or tenant identifiers into labels.
[Protocol(TestProtocols.TestQuality)]
[Collection("Performance")]
public sealed class RasterQueueSaturationAndBatchSpendLoadTests : IClassFixture<TestWebApplicationFactory>, IDisposable
{
    private const string AdminPassword = "raster-load-signals-admin-key";
    private const int ConcurrentBatchJobs = 24;

    private readonly WebApplicationFactory<Program> _factory;

    public RasterQueueSaturationAndBatchSpendLoadTests(TestWebApplicationFactory factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
        });
    }

    public void Dispose() => _factory.Dispose();

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    [Endpoint("GET /metrics")]
    public async Task ConcurrentRasterLoad_ExposesQueueSaturationAndBatchSpendDashboardSignalsOnMetrics()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword);
        (await client.GetAsync("/healthz/live")).EnsureSuccessStatusCode();

        var now = DateTimeOffset.UtcNow;
        var saturatedQueue = BuildSaturatedRasterQueue(now);
        RasterQueueAge.Update(saturatedQueue, now);

        var totalExpectedCost = await SimulateConcurrentBatchSpendAsync(now);
        totalExpectedCost.Should().BeGreaterThan(0m);

        using var response = await client.GetAsync("/metrics");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var exposition = await response.Content.ReadAsStringAsync();

        exposition.Should().Contain("raster_execution_queue_age{");
        exposition.Should().Contain("placement=\"local\"");
        exposition.Should().Contain("placement=\"batch\"");
        exposition.Should().Contain("raster_batch_requested_vcpus_count{");
        exposition.Should().Contain("raster_batch_requested_memory_count{");
        exposition.Should().Contain("raster_batch_attempts_total{");
        exposition.Should().Contain("raster_batch_status_transitions_total{");
        exposition.Should().Contain("raster_batch_estimated_cost_total{");
        exposition.Should().NotContain("secret-tenant-load");
        exposition.Should().NotContain("arn:aws:batch:");
    }

    private static ExecutionJobRecord[] BuildSaturatedRasterQueue(DateTimeOffset now)
    {
        var jobs = new List<ExecutionJobRecord>(ConcurrentBatchJobs * 2);
        for (var i = 0; i < ConcurrentBatchJobs; i++)
        {
            jobs.Add(CreateQueuedJob($"load-local-{i}", BatchComputeTargetKind.LocalProcess, now.AddMinutes(-(6 + (i % 5)))));
            jobs.Add(CreateQueuedJob($"load-batch-{i}", BatchComputeTargetKind.AwsBatch, now.AddMinutes(-(18 + (i % 6)))));
        }

        return [.. jobs];
    }

    private static ExecutionJobRecord CreateQueuedJob(
        string operationId,
        BatchComputeTargetKind target,
        DateTimeOffset createdAt) => new()
        {
            OperationId = operationId,
            Status = ExecutionJobStatus.Queued,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
            AttemptCount = target == BatchComputeTargetKind.AwsBatch ? 1 : 0,
            Spec = new ExecutionJobSpec
            {
                TargetKind = target,
                Backend = target == BatchComputeTargetKind.AwsBatch
                    ? AwsBatchComputeBackend.AdapterBackendName
                    : LocalBatchComputeBackend.BackendId,
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "raster.reproject",
                RuntimeProfile = RuntimeProfiles.Native,
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["tenant"] = "secret-tenant-load",
                    [AwsBatchParameterKeys.JobQueueArn] = "arn:aws:batch:us-west-2:123456789012:job-queue/raster-load",
                },
            },
        };

    private static async Task<decimal> SimulateConcurrentBatchSpendAsync(DateTimeOffset now)
    {
        var costs = new decimal[ConcurrentBatchJobs];
        await Parallel.ForEachAsync(Enumerable.Range(0, ConcurrentBatchJobs), async (index, _) =>
        {
            await Task.Yield();
            var pricingModel = index % 2 == 0 ? RasterBatchPricingModel.OnDemand : RasterBatchPricingModel.Spot;
            var submitted = new RasterBatchCostMetadata
            {
                RequestedVcpus = 4d,
                RequestedMemoryBytes = 8L * 1024 * 1024 * 1024,
                RequestedScratchBytes = 100L * 1024 * 1024 * 1024,
                AttemptCount = 1,
                Status = RasterBatchJobStatus.Submitted,
                PricingModel = pricingModel,
                CurrencyCode = RasterBatchPricingSchedule.DefaultCurrencyCode,
                PricingVersion = RasterBatchPricingSchedule.DefaultPricingVersion,
            };
            var completed = RasterBatchCostEstimator.ApplyCostEstimate(
                submitted with { Status = RasterBatchJobStatus.Succeeded, ObservedRunSeconds = 900d + (index * 30d) },
                RasterBatchPricingSchedule.Default,
                now);

            RasterExecutionMetrics.RecordBatchSubmission(submitted);
            RasterExecutionMetrics.RecordBatchTransition(submitted, completed);
            costs[index] = completed.EstimatedCost ?? 0m;
        });

        return costs.Sum();
    }
}
