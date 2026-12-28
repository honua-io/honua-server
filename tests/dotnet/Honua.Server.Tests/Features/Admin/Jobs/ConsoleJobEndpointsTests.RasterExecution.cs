// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin.Jobs;

public sealed partial class ConsoleJobEndpointsTests
{
    private const string RasterJobId = "job-raster-telemetry";

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/jobs/{jobId}")]
    public async Task GetJobDetail_ForRasterJob_ReturnsEstimateActualAndFailureClass()
    {
        SeedRasterJob(RasterExecutionTelemetryJson.Serialize(FailedRasterExecution()));

        using var detail = await ReadJsonAsync(await _client.GetAsync($"/api/v1/admin/jobs/{RasterJobId}"));

        var execution = detail.RootElement.GetProperty("rasterExecution");
        execution.GetProperty("placement").GetString().Should().Be("local");
        execution.GetProperty("failureClass").GetString().Should().Be("scratch-capacity");
        execution.GetProperty("reasonCode").GetString().Should().Be("scratch-exhausted");
        execution.GetProperty("estimate").GetProperty("expectedScratchBytes").GetInt64().Should().Be(4096);
        execution.GetProperty("actual").GetProperty("peakScratchBytes").GetInt64().Should().Be(8192);
        execution.GetProperty("actual").TryGetProperty("peakRssBytes", out _)
            .Should().BeFalse("an unobserved value is absent, not zero");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/jobs/{jobId}")]
    public async Task GetJobDetail_ForBatchRasterJob_ReturnsRequestedResourcesAndApproximateCost()
    {
        SeedRasterJob(RasterExecutionTelemetryJson.Serialize(SucceededBatchRasterExecution()));

        using var detail = await ReadJsonAsync(await _client.GetAsync($"/api/v1/admin/jobs/{RasterJobId}"));

        var execution = detail.RootElement.GetProperty("rasterExecution");
        execution.GetProperty("placement").GetString().Should().Be("batch");
        var batch = execution.GetProperty("batch");
        batch.GetProperty("requestedVcpus").GetDouble().Should().Be(4d);
        batch.GetProperty("requestedMemoryBytes").GetInt64().Should().Be(8L * 1024 * 1024 * 1024);
        batch.GetProperty("requestedScratchBytes").GetInt64().Should().Be(100L * 1024 * 1024 * 1024);
        batch.GetProperty("attemptCount").GetInt32().Should().Be(2);
        batch.GetProperty("status").GetString().Should().Be("succeeded");
        batch.GetProperty("observedRunSeconds").GetDouble().Should().Be(900d);
        batch.GetProperty("estimatedCost").GetDecimal().Should().BeGreaterThan(0m);
        batch.GetProperty("currencyCode").GetString().Should().Be("USD");
        batch.GetProperty("pricingModel").GetString().Should().Be("on-demand");
        batch.GetProperty("pricingVersion").GetString().Should().Be(RasterBatchPricingSchedule.DefaultPricingVersion);
    }

    private static RasterExecutionTelemetrySummary SucceededBatchRasterExecution() => FailedRasterExecution() with
    {
        Placement = RasterExecutionPlacement.Batch,
        BackendFamily = RasterTelemetryBackendFamily.AwsBatch,
        Outcome = RasterTelemetryOutcome.Succeeded,
        FailureClass = null,
        ReasonCode = "ok",
        Batch = RasterBatchCostEstimator.ApplyCostEstimate(
            new RasterBatchCostMetadata
            {
                RequestedVcpus = 4d,
                RequestedMemoryBytes = 8L * 1024 * 1024 * 1024,
                RequestedScratchBytes = 100L * 1024 * 1024 * 1024,
                AttemptCount = 2,
                Status = RasterBatchJobStatus.Succeeded,
                ObservedRunSeconds = 900d,
                PricingModel = RasterBatchPricingModel.OnDemand,
            },
            RasterBatchPricingSchedule.Default,
            new DateTimeOffset(2026, 12, 28, 4, 0, 0, TimeSpan.Zero)),
    };

    [IntegrationTheory]
    [InlineData(null)]
    [InlineData("{not json")]
    [InlineData("""{"version":9999}""")]
    [Endpoint("GET /api/v1/admin/jobs/{jobId}")]
    public async Task GetJobDetail_WithoutAReadableRasterSummary_StillReturnsTheJob(string? storedSummary)
    {
        SeedRasterJob(storedSummary);

        var response = await _client.GetAsync($"/api/v1/admin/jobs/{RasterJobId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var detail = await ReadJsonAsync(response);
        detail.RootElement.TryGetProperty("rasterExecution", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/retry")]
    public async Task Retry_ForRasterJob_DropsTheMeasurementsOfTheOldRun()
    {
        SeedRasterJob(RasterExecutionTelemetryJson.Serialize(FailedRasterExecution()));

        var response = await _client.PostAsync($"/api/v1/admin/jobs/{RasterJobId}/retry", null);

        response.IsSuccessStatusCode.Should().BeTrue();
        (await _jobStore.GetAsync(RasterJobId))!.RasterExecutionJson.Should().BeNull();
    }

    private void SeedRasterJob(string? storedSummary)
        => _jobStore.Set(CreateJob(RasterJobId, ExecutionJobStatus.Failed, DateTimeOffset.UtcNow.AddMinutes(-5), "corr-raster") with
        {
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-3),
            RasterExecutionJson = storedSummary,
        });

    private static RasterExecutionTelemetrySummary FailedRasterExecution() => new()
    {
        Placement = RasterExecutionPlacement.Local,
        BackendFamily = RasterTelemetryBackendFamily.LocalNative,
        WorkerVersion = "1.0.0",
        InputResidencies = [RasterInputResidency.StagedArtifact],
        Admission = RasterTelemetryAdmissionClass.Accepted,
        Outcome = RasterTelemetryOutcome.Failed,
        FailureClass = RasterTelemetryFailureClass.ScratchCapacity,
        ReasonCode = "scratch-exhausted",
        Estimate = new RasterExecutionEstimateSummary { SourceCount = 1, ExpectedScratchBytes = 4096, UsesMeasuredInput = false },
        Actual = new RasterExecutionActualSummary { PeakScratchBytes = 8192 },
    };
}
