// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Geoprocessing.Raster;

public sealed record RasterBatchPricingSchedule
{
    public const string DefaultCurrencyCode = "USD";
    public const string DefaultPricingVersion = "aws-batch-fargate-us-2026-01";

    public static RasterBatchPricingSchedule Default { get; } = new();

    public RasterBatchPricingModel DefaultPricingModel { get; init; } = RasterBatchPricingModel.OnDemand;

    public string CurrencyCode { get; init; } = DefaultCurrencyCode;

    public string PricingVersion { get; init; } = DefaultPricingVersion;

    public decimal VcpuHourRate { get; init; } = 0.04048m;

    public decimal MemoryGibHourRate { get; init; } = 0.004445m;

    public decimal EphemeralStorageGibHourRate { get; init; } = 0.000111m;

    public decimal FreeEphemeralStorageGib { get; init; } = 20m;

    public decimal GpuHourRate { get; init; } = 0.526m;

    public decimal SpotDiscountFactor { get; init; } = 0.30m;

    public decimal BlendedDiscountFactor { get; init; } = 0.65m;

    public int MinimumBillableSeconds { get; init; } = 60;
}

public static class RasterBatchCostEstimator
{
    private const decimal BytesPerGib = 1024m * 1024m * 1024m;
    private const decimal SecondsPerHour = 3600m;

    public static RasterBatchPricingModel ParsePricingModel(
        string? raw,
        RasterBatchPricingModel fallback = RasterBatchPricingModel.Unknown)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "on-demand" or "ondemand" => RasterBatchPricingModel.OnDemand,
            "spot" => RasterBatchPricingModel.Spot,
            "blended" => RasterBatchPricingModel.Blended,
            _ => RasterBatchPricingModel.Unknown,
        };
    }

    public static RasterBatchJobStatus MapAwsBatchStatus(string? awsStatus)
    {
        if (string.IsNullOrWhiteSpace(awsStatus))
        {
            return RasterBatchJobStatus.Unknown;
        }

        return awsStatus.Trim().ToUpperInvariant() switch
        {
            "SUBMITTED" => RasterBatchJobStatus.Submitted,
            "PENDING" => RasterBatchJobStatus.Pending,
            "RUNNABLE" => RasterBatchJobStatus.Runnable,
            "STARTING" => RasterBatchJobStatus.Starting,
            "RUNNING" => RasterBatchJobStatus.Running,
            "SUCCEEDED" => RasterBatchJobStatus.Succeeded,
            "FAILED" => RasterBatchJobStatus.Failed,
            "CANCELLED" => RasterBatchJobStatus.Cancelled,
            _ => RasterBatchJobStatus.Unknown,
        };
    }

    public static RasterTelemetryOutcome MapOutcome(RasterBatchJobStatus status) => status switch
    {
        RasterBatchJobStatus.Succeeded => RasterTelemetryOutcome.Succeeded,
        RasterBatchJobStatus.Failed => RasterTelemetryOutcome.Failed,
        RasterBatchJobStatus.Cancelled => RasterTelemetryOutcome.Cancelled,
        RasterBatchJobStatus.Submitted
            or RasterBatchJobStatus.Pending
            or RasterBatchJobStatus.Runnable
            or RasterBatchJobStatus.Starting
            or RasterBatchJobStatus.Running => RasterTelemetryOutcome.InProgress,
        _ => RasterTelemetryOutcome.Unknown,
    };

    // Approximate allocation cost from requested compute resources and observed run seconds.
    // Never intended as exact cloud invoice reconciliation.
    public static RasterBatchCostMetadata ApplyCostEstimate(
        RasterBatchCostMetadata metadata,
        RasterBatchPricingSchedule? schedule,
        DateTimeOffset pricedAt)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var active = schedule ?? RasterBatchPricingSchedule.Default;
        var currency = string.IsNullOrWhiteSpace(active.CurrencyCode)
            ? RasterBatchPricingSchedule.DefaultCurrencyCode
            : active.CurrencyCode.Trim().ToUpperInvariant();
        var pricingVersion = string.IsNullOrWhiteSpace(active.PricingVersion)
            ? RasterBatchPricingSchedule.DefaultPricingVersion
            : active.PricingVersion.Trim();

        if (metadata.ObservedRunSeconds is not (> 0 and < double.PositiveInfinity)
            || metadata.PricingModel == RasterBatchPricingModel.Unknown
            || !HasBillableResources(metadata))
        {
            return metadata with
            {
                CurrencyCode = currency,
                PricingVersion = pricingVersion,
                EstimatedCost = null,
                PricedAt = null,
            };
        }

        var estimated = ComputeEstimatedCost(metadata, active);
        return metadata with
        {
            EstimatedCost = estimated,
            CurrencyCode = currency,
            PricingVersion = pricingVersion,
            PricedAt = pricedAt,
        };
    }

    private static decimal ComputeEstimatedCost(
        RasterBatchCostMetadata metadata,
        RasterBatchPricingSchedule active)
    {
        var billableSeconds = Math.Max(metadata.ObservedRunSeconds!.Value, Math.Max(0, active.MinimumBillableSeconds));
        var billableHours = (decimal)billableSeconds / SecondsPerHour;
        var multiplier = ResolveDiscountMultiplier(metadata.PricingModel, active);
        var vcpus = Math.Max(0m, (decimal)(metadata.RequestedVcpus ?? 0d));
        var memoryGib = Math.Max(0m, (decimal)(metadata.RequestedMemoryBytes ?? 0L) / BytesPerGib);
        var gpuCount = Math.Max(0m, (decimal)(metadata.RequestedGpuCount ?? 0));
        var scratchGib = Math.Max(0m, (decimal)(metadata.RequestedScratchBytes ?? 0L) / BytesPerGib);
        var billableScratchGib = Math.Max(0m, scratchGib - Math.Max(0m, active.FreeEphemeralStorageGib));

        var computeCost = ((vcpus * Math.Max(0m, active.VcpuHourRate))
            + (memoryGib * Math.Max(0m, active.MemoryGibHourRate))
            + (gpuCount * Math.Max(0m, active.GpuHourRate))) * billableHours * multiplier;
        var storageCost = billableScratchGib * Math.Max(0m, active.EphemeralStorageGibHourRate) * billableHours;
        return Math.Round(computeCost + storageCost, 6, MidpointRounding.AwayFromZero);
    }

    private static bool HasBillableResources(RasterBatchCostMetadata metadata)
        => metadata.RequestedVcpus is > 0
            || metadata.RequestedMemoryBytes is > 0
            || metadata.RequestedGpuCount is > 0;

    private static decimal ResolveDiscountMultiplier(
        RasterBatchPricingModel pricingModel,
        RasterBatchPricingSchedule schedule) => pricingModel switch
        {
            RasterBatchPricingModel.OnDemand => 1m,
            RasterBatchPricingModel.Spot => Math.Clamp(schedule.SpotDiscountFactor, 0m, 1m),
            RasterBatchPricingModel.Blended => Math.Clamp(schedule.BlendedDiscountFactor, 0m, 1m),
            _ => 0m,
        };
}
