// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Raster;
using Xunit;

namespace Honua.Core.Tests.Features.Geoprocessing;

public sealed class RasterBatchCostEstimatorTests
{
    private static readonly DateTimeOffset PricedAt = new(2026, 12, 28, 4, 0, 0, TimeSpan.Zero);

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("on-demand", RasterBatchPricingModel.OnDemand)]
    [InlineData("ondemand", RasterBatchPricingModel.OnDemand)]
    [InlineData("SPOT", RasterBatchPricingModel.Spot)]
    [InlineData("blended", RasterBatchPricingModel.Blended)]
    [InlineData("enterprise-secret-tier", RasterBatchPricingModel.Unknown)]
    [InlineData(null, RasterBatchPricingModel.OnDemand)]
    public void ParsePricingModel_MapsCanonicalValuesAndFailsClosed(string? raw, RasterBatchPricingModel expected)
    {
        RasterBatchCostEstimator.ParsePricingModel(raw, RasterBatchPricingModel.OnDemand)
            .Should().Be(expected);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ApplyCostEstimate_ComputesOnDemandSpotAndBlendedEstimatesWithMinimumFloorAndScratch()
    {
        var baseMetadata = new RasterBatchCostMetadata
        {
            RequestedVcpus = 4d,
            RequestedMemoryBytes = 8L * 1024 * 1024 * 1024,
            RequestedGpuCount = 1,
            RequestedScratchBytes = 100L * 1024 * 1024 * 1024,
            AttemptCount = 1,
            Status = RasterBatchJobStatus.Succeeded,
            ObservedRunSeconds = 3600d,
            PricingModel = RasterBatchPricingModel.OnDemand,
        };

        var onDemand = RasterBatchCostEstimator.ApplyCostEstimate(baseMetadata, RasterBatchPricingSchedule.Default, PricedAt);
        var spot = RasterBatchCostEstimator.ApplyCostEstimate(
            baseMetadata with { PricingModel = RasterBatchPricingModel.Spot },
            RasterBatchPricingSchedule.Default,
            PricedAt);
        var blended = RasterBatchCostEstimator.ApplyCostEstimate(
            baseMetadata with { PricingModel = RasterBatchPricingModel.Blended },
            RasterBatchPricingSchedule.Default,
            PricedAt);

        onDemand.CurrencyCode.Should().Be("USD");
        onDemand.PricingVersion.Should().Be(RasterBatchPricingSchedule.DefaultPricingVersion);
        onDemand.PricedAt.Should().Be(PricedAt);
        onDemand.EstimatedCost.Should().Be(0.732360m);
        spot.EstimatedCost.Should().BeLessThan(blended.EstimatedCost!.Value);
        blended.EstimatedCost.Should().BeLessThan(onDemand.EstimatedCost!.Value);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ApplyCostEstimate_EnforcesMinimumBillableSecondsAndLeavesUnobservedRunsNull()
    {
        var shortRun = new RasterBatchCostMetadata
        {
            RequestedVcpus = 2d,
            RequestedMemoryBytes = 4L * 1024 * 1024 * 1024,
            Status = RasterBatchJobStatus.Succeeded,
            ObservedRunSeconds = 12d,
            PricingModel = RasterBatchPricingModel.OnDemand,
        };

        var pricedShort = RasterBatchCostEstimator.ApplyCostEstimate(shortRun, RasterBatchPricingSchedule.Default, PricedAt);
        var pricedFullMinute = RasterBatchCostEstimator.ApplyCostEstimate(
            shortRun with { ObservedRunSeconds = 60d },
            RasterBatchPricingSchedule.Default,
            PricedAt);
        var unobserved = RasterBatchCostEstimator.ApplyCostEstimate(
            shortRun with { ObservedRunSeconds = null },
            RasterBatchPricingSchedule.Default,
            PricedAt);
        var unknownPricing = RasterBatchCostEstimator.ApplyCostEstimate(
            shortRun with { PricingModel = RasterBatchPricingModel.Unknown },
            RasterBatchPricingSchedule.Default,
            PricedAt);

        pricedShort.EstimatedCost.Should().Be(pricedFullMinute.EstimatedCost);
        unobserved.EstimatedCost.Should().BeNull();
        unobserved.PricedAt.Should().BeNull();
        unknownPricing.EstimatedCost.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordBatchSubmissionAndTransition_EmitAllowlistedTagsOnlyAndAvoidDoubleCostCounting()
    {
        var recorded = new List<(string Name, double Value, Dictionary<string, object?> Tags)>();
        using var listener = CaptureRasterBatchMetrics(recorded);

        var submitted = new RasterBatchCostMetadata
        {
            RequestedVcpus = 4d,
            RequestedMemoryBytes = 8L * 1024 * 1024 * 1024,
            RequestedGpuCount = 1,
            AttemptCount = 1,
            Status = RasterBatchJobStatus.Submitted,
            PricingModel = RasterBatchPricingModel.Spot,
        };
        var completed = RasterBatchCostEstimator.ApplyCostEstimate(
            submitted with { Status = RasterBatchJobStatus.Succeeded, ObservedRunSeconds = 1800d },
            RasterBatchPricingSchedule.Default,
            PricedAt);

        RasterExecutionMetrics.RecordBatchSubmission(submitted);
        RasterExecutionMetrics.RecordBatchTransition(submitted, completed);
        RasterExecutionMetrics.RecordBatchTransition(completed, completed);

        recorded.Should().OnlyContain(entry =>
            entry.Tags.Keys.All(RasterExecutionTelemetry.IsAllowedMetricDimension));
        recorded.Where(static e => e.Name == RasterExecutionTelemetry.Metrics.BatchRequestedVcpus)
            .Should().ContainSingle().Which.Value.Should().Be(4d);
        recorded.Where(static e => e.Name == RasterExecutionTelemetry.Metrics.BatchRequestedGpus)
            .Should().ContainSingle().Which.Value.Should().Be(1d);
        recorded.Where(static e => e.Name == RasterExecutionTelemetry.Metrics.BatchAttempts)
            .Should().ContainSingle().Which.Value.Should().Be(1d);
        recorded.Where(static e => e.Name == RasterExecutionTelemetry.Metrics.BatchEstimatedCost && e.Value > 0d)
            .Should().ContainSingle().Which.Value.Should().BeApproximately((double)completed.EstimatedCost!.Value, 1e-6);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(RasterBatchJobStatus.Submitted)]
    [InlineData(RasterBatchJobStatus.Pending)]
    [InlineData(RasterBatchJobStatus.Runnable)]
    [InlineData(RasterBatchJobStatus.Starting)]
    [InlineData(RasterBatchJobStatus.Running)]
    [InlineData(RasterBatchJobStatus.Unknown)]
    public void MapOutcome_NonTerminalOrUnknownStatus_DoesNotReturnSucceeded(RasterBatchJobStatus status)
    {
        RasterBatchCostEstimator.MapOutcome(status).Should().NotBe(RasterTelemetryOutcome.Succeeded);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(RasterBatchJobStatus.Succeeded, RasterTelemetryOutcome.Succeeded)]
    [InlineData(RasterBatchJobStatus.Failed, RasterTelemetryOutcome.Failed)]
    [InlineData(RasterBatchJobStatus.Cancelled, RasterTelemetryOutcome.Cancelled)]
    public void MapOutcome_TerminalStatus_ReturnsMatchingOutcome(
        RasterBatchJobStatus status,
        RasterTelemetryOutcome expected)
    {
        RasterBatchCostEstimator.MapOutcome(status).Should().Be(expected);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RecordBatchSubmission_NonTerminalStatus_DoesNotTagOutcomeAsSucceeded()
    {
        var recorded = new List<(string Name, double Value, Dictionary<string, object?> Tags)>();
        using var listener = CaptureRasterBatchMetrics(recorded);

        var submitted = new RasterBatchCostMetadata
        {
            RequestedVcpus = 2d,
            RequestedMemoryBytes = 4L * 1024 * 1024 * 1024,
            AttemptCount = 1,
            Status = RasterBatchJobStatus.Submitted,
            PricingModel = RasterBatchPricingModel.OnDemand,
        };

        RasterExecutionMetrics.RecordBatchSubmission(submitted);

        var attemptEvent = recorded.Single(static e => e.Name == RasterExecutionTelemetry.Metrics.BatchAttempts);
        attemptEvent.Tags[RasterExecutionTelemetry.Dimensions.Outcome].Should().NotBe("succeeded");
    }

    private static MeterListener CaptureRasterBatchMetrics(
        List<(string Name, double Value, Dictionary<string, object?> Tags)> recorded)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, active) =>
        {
            if (instrument.Meter.Name == RasterExecutionMetrics.MeterName
                && instrument.Name.StartsWith("raster.batch.", StringComparison.Ordinal))
            {
                active.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((inst, value, tags, _) =>
            recorded.Add((inst.Name, value, tags.ToArray().ToDictionary(static t => t.Key, static t => t.Value))));
        listener.SetMeasurementEventCallback<long>((inst, value, tags, _) =>
            recorded.Add((inst.Name, value, tags.ToArray().ToDictionary(static t => t.Key, static t => t.Value))));
        listener.Start();
        return listener;
    }
}
