// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.Features.Admin;

internal sealed class LayerPublishingOptions
{
    public const string SectionName = "LayerPublishing";

    public const int DefaultMaterializationTimeoutSeconds = 300;

    public const int MaximumMaterializationTimeoutSeconds = 3600;

    public int MaterializationTimeoutSeconds { get; set; } = DefaultMaterializationTimeoutSeconds;

    // Background publishes measured about 100 µs per row on a 2 vCPU PostGIS; the budget allows twice that.
    public const int AsyncMaterializationMicrosecondsPerRow = 200;

    public const int DefaultAsyncMaterializationTimeoutCeilingSeconds = 14_400;

    public const int MaximumAsyncMaterializationTimeoutCeilingSeconds = 43_200;

    public int AsyncMaterializationTimeoutCeilingSeconds { get; set; } = DefaultAsyncMaterializationTimeoutCeilingSeconds;

    public const int DefaultAsyncPublishRowThreshold = 10_000;

    public const int DefaultMaterializationBatchSize = 5_000;

    public const int DefaultInlineFeatureDeleteLimit = 5_000;

    public const int DefaultFeatureCleanupBatchSize = 10_000;

    public int AsyncPublishRowThreshold { get; set; } = DefaultAsyncPublishRowThreshold;

    public int MaterializationBatchSize { get; set; } = DefaultMaterializationBatchSize;

    public int InlineFeatureDeleteLimit { get; set; } = DefaultInlineFeatureDeleteLimit;

    public int FeatureCleanupBatchSize { get; set; } = DefaultFeatureCleanupBatchSize;

    public const int DefaultValidationSampleRows = 100_000;

    public const int DefaultValidationTimeoutSeconds = 20;

    public int ValidationSampleRows { get; set; } = DefaultValidationSampleRows;

    public int ValidationTimeoutSeconds { get; set; } = DefaultValidationTimeoutSeconds;

    internal static bool IsValidMaterializationTimeout(int seconds)
        => seconds is >= 1 and <= MaximumMaterializationTimeoutSeconds;

    internal bool HasValidAsyncMaterializationTimeoutCeiling()
        => AsyncMaterializationTimeoutCeilingSeconds >= MaterializationTimeoutSeconds
            && AsyncMaterializationTimeoutCeilingSeconds <= MaximumAsyncMaterializationTimeoutCeilingSeconds;

    // Between the fixed budget and the ceiling, which startup validation keeps at or above the fixed budget.
    internal int GetAsyncMaterializationTimeoutSeconds(long rowCount)
    {
        var fixedBudget = GetValidatedMaterializationTimeoutSeconds();
        ArgumentOutOfRangeException.ThrowIfLessThan(AsyncMaterializationTimeoutCeilingSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            AsyncMaterializationTimeoutCeilingSeconds, MaximumAsyncMaterializationTimeoutCeilingSeconds);
        var scaled = Math.Ceiling(Math.Max(rowCount, 0) * (AsyncMaterializationMicrosecondsPerRow / 1_000_000d));
        return (int)Math.Max(fixedBudget, Math.Min(scaled, AsyncMaterializationTimeoutCeilingSeconds));
    }

    internal static bool IsValidAsyncPublishRowThreshold(int threshold) => threshold >= 0;

    internal static bool IsValidMaterializationBatchSize(int batchSize) => batchSize >= 1;

    internal int GetValidatedMaterializationTimeoutSeconds()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaterializationTimeoutSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            MaterializationTimeoutSeconds, MaximumMaterializationTimeoutSeconds);
        return MaterializationTimeoutSeconds;
    }

    internal int GetValidatedAsyncPublishRowThreshold()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(AsyncPublishRowThreshold);
        return AsyncPublishRowThreshold;
    }

    internal int GetValidatedMaterializationBatchSize()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaterializationBatchSize, 1);
        return MaterializationBatchSize;
    }

    internal int GetValidatedInlineFeatureDeleteLimit()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(InlineFeatureDeleteLimit);
        return InlineFeatureDeleteLimit;
    }

    internal int GetValidatedFeatureCleanupBatchSize()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(FeatureCleanupBatchSize, 1);
        return FeatureCleanupBatchSize;
    }

    internal int GetValidatedValidationSampleRows()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ValidationSampleRows, 1);
        return ValidationSampleRows;
    }

    internal int GetValidatedValidationTimeoutSeconds()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ValidationTimeoutSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(ValidationTimeoutSeconds, MaximumMaterializationTimeoutSeconds);
        return ValidationTimeoutSeconds;
    }
}
