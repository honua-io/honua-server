// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.ControlPlane;

internal sealed class AwsBatchPricingOptions
{
    public string PricingModel { get; set; } = "on-demand";

    public string CurrencyCode { get; set; } = RasterBatchPricingSchedule.DefaultCurrencyCode;

    public string PricingVersion { get; set; } = RasterBatchPricingSchedule.DefaultPricingVersion;

    public decimal VcpuHourRate { get; set; } = RasterBatchPricingSchedule.Default.VcpuHourRate;

    public decimal MemoryGibHourRate { get; set; } = RasterBatchPricingSchedule.Default.MemoryGibHourRate;

    public decimal EphemeralStorageGibHourRate { get; set; } = RasterBatchPricingSchedule.Default.EphemeralStorageGibHourRate;

    public decimal FreeEphemeralStorageGib { get; set; } = RasterBatchPricingSchedule.Default.FreeEphemeralStorageGib;

    public decimal GpuHourRate { get; set; } = RasterBatchPricingSchedule.Default.GpuHourRate;

    public decimal SpotDiscountFactor { get; set; } = RasterBatchPricingSchedule.Default.SpotDiscountFactor;

    public decimal BlendedDiscountFactor { get; set; } = RasterBatchPricingSchedule.Default.BlendedDiscountFactor;

    public int MinimumBillableSeconds { get; set; } = RasterBatchPricingSchedule.Default.MinimumBillableSeconds;

    internal RasterBatchPricingSchedule ToSchedule() => new()
    {
        DefaultPricingModel = RasterBatchCostEstimator.ParsePricingModel(PricingModel, RasterBatchPricingModel.OnDemand),
        CurrencyCode = CurrencyCode,
        PricingVersion = PricingVersion,
        VcpuHourRate = VcpuHourRate,
        MemoryGibHourRate = MemoryGibHourRate,
        EphemeralStorageGibHourRate = EphemeralStorageGibHourRate,
        FreeEphemeralStorageGib = FreeEphemeralStorageGib,
        GpuHourRate = GpuHourRate,
        SpotDiscountFactor = SpotDiscountFactor,
        BlendedDiscountFactor = BlendedDiscountFactor,
        MinimumBillableSeconds = MinimumBillableSeconds,
    };
}

internal sealed class AwsBatchObservationTelemetryInput
{
    public required ExecutionJobRecord Job { get; init; }

    public required AwsBatchJobState State { get; init; }

    public required ExecutionJobStatus MappedStatus { get; init; }

    public required AwsBatchExecutionOptions Options { get; init; }

    public required DateTimeOffset ObservedAt { get; init; }
}

internal static class AwsBatchRasterTelemetry
{
    private const long BytesPerMib = 1024L * 1024L;
    private const long BytesPerGib = 1024L * 1024L * 1024L;

    internal static bool IsRasterBatchJob(ExecutionJobRecord job)
        => job is { Spec.Kind: ExecutionJobKind.Geoprocessing, Spec.TargetKind: BatchComputeTargetKind.AwsBatch }
            && string.Equals(RuntimeProfiles.Normalize(job.Spec.RuntimeProfile), RuntimeProfiles.Native, StringComparison.Ordinal);

    internal static RasterBatchCostMetadata? ForSubmission(
        ExecutionJobRecord job,
        AwsBatchExecutionOptions options,
        RasterBatchJobStatus status)
    {
        if (!IsRasterBatchJob(job))
        {
            return null;
        }

        var schedule = options.Pricing.ToSchedule();
        var metadata = CreateBaseMetadata(job, schedule) with
        {
            AttemptCount = Math.Max(1, job.AttemptCount + 1),
            Status = status,
        };
        TagActiveSpan(metadata.Status);
        return metadata;
    }

    internal static RasterBatchCostMetadata? ForObservation(AwsBatchObservationTelemetryInput input)
    {
        if (!IsRasterBatchJob(input.Job))
        {
            return null;
        }

        var schedule = input.Options.Pricing.ToSchedule();
        var batchStatus = input.MappedStatus == ExecutionJobStatus.Cancelled
            ? RasterBatchJobStatus.Cancelled
            : RasterBatchCostEstimator.MapAwsBatchStatus(input.State.Status);
        var attemptCount = Math.Max(Math.Max(1, input.Job.AttemptCount), input.State.AttemptCount ?? 0);
        var fallbackRunSeconds = RasterExecutionTelemetryJson.TryDeserialize(input.Job.RasterExecutionJson)?.Batch?.ObservedRunSeconds;
        var metadata = CreateBaseMetadata(input.Job, schedule) with
        {
            AttemptCount = attemptCount,
            Status = batchStatus,
            ObservedRunSeconds = input.State.ObservedRunSeconds ?? fallbackRunSeconds,
        };

        if (input.MappedStatus.IsTerminal())
        {
            metadata = RasterBatchCostEstimator.ApplyCostEstimate(metadata, schedule, input.ObservedAt);
        }

        TagActiveSpan(metadata.Status);
        return metadata;
    }

    private static RasterBatchCostMetadata CreateBaseMetadata(
        ExecutionJobRecord job,
        RasterBatchPricingSchedule schedule)
    {
        var parameters = job.Spec.Parameters;
        var requestedVcpus = TryParsePositiveDouble(parameters, AwsBatchParameterKeys.Vcpus);
        var memoryMib = TryParsePositiveLong(parameters, AwsBatchParameterKeys.MemoryMib);
        var gpuCount = TryParsePositiveInt(parameters, AwsBatchParameterKeys.GpuCount);
        var ephemeralGib = TryParsePositiveLong(parameters, AwsBatchParameterKeys.EphemeralGib);
        var pricingModel = parameters.TryGetValue(AwsBatchParameterKeys.PricingModel, out var rawPricing)
            ? RasterBatchCostEstimator.ParsePricingModel(rawPricing, schedule.DefaultPricingModel)
            : schedule.DefaultPricingModel;

        return new RasterBatchCostMetadata
        {
            RequestedVcpus = requestedVcpus,
            RequestedMemoryBytes = memoryMib is { } mib ? checked(mib * BytesPerMib) : null,
            RequestedGpuCount = gpuCount,
            RequestedScratchBytes = ephemeralGib is { } gib ? checked(gib * BytesPerGib) : null,
            PricingModel = pricingModel,
            CurrencyCode = schedule.CurrencyCode,
            PricingVersion = schedule.PricingVersion,
        };
    }

    private static void TagActiveSpan(RasterBatchJobStatus status)
    {
        if (Activity.Current is not { } activity)
        {
            return;
        }

        activity.SetTag(
            RasterExecutionTelemetry.TraceAttributes.Placement,
            RasterExecutionTelemetry.PlacementValue(RasterExecutionPlacement.Batch));
        activity.SetTag(
            RasterExecutionTelemetry.TraceAttributes.BatchStatus,
            RasterExecutionTelemetry.BatchStatusValue(status));
    }

    private static double? TryParsePositiveDouble(IReadOnlyDictionary<string, string> parameters, string key)
        => parameters.TryGetValue(key, out var raw)
            && !string.IsNullOrWhiteSpace(raw)
            && double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed)
            && parsed > 0d
                ? parsed
                : null;

    private static long? TryParsePositiveLong(IReadOnlyDictionary<string, string> parameters, string key)
        => parameters.TryGetValue(key, out var raw)
            && !string.IsNullOrWhiteSpace(raw)
            && long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0
                ? parsed
                : null;

    private static int? TryParsePositiveInt(IReadOnlyDictionary<string, string> parameters, string key)
        => parameters.TryGetValue(key, out var raw)
            && !string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0
                ? parsed
                : null;
}
