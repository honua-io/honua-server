// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;

namespace Honua.Core.Configuration;

public sealed class HeavyWorkAdmissionOptions
{
    public const string SectionName = "Limits:HeavyWork";

    public const double DefaultMemoryHighWaterMarkRatio = 0.85;
    public const int DefaultAcquireTimeoutMs = 0;
    public const int DefaultRetryAfterSeconds = 2;
    public const int DefaultMemoryPressureRetryAfterSeconds = 5;

    private const int MaximumOperationLimit = 256;
    private const int MaximumAcquireTimeoutMs = 30_000;
    private int? _acquireTimeoutMs;

    public bool Enabled { get; set; } = true;

    [Range(0, MaximumOperationLimit)]
    public int MaxConcurrentOperations { get; set; }

    [Range(0, MaximumOperationLimit)]
    public int MaxQueuedOperations { get; set; }

    [Range(0.5, 0.99)]
    public double MemoryHighWaterMarkRatio { get; set; } = DefaultMemoryHighWaterMarkRatio;

    [Range(0, MaximumAcquireTimeoutMs)]
    public int AcquireTimeoutMs
    {
        get => _acquireTimeoutMs ?? DefaultAcquireTimeoutMs;
        set => _acquireTimeoutMs = value;
    }

    [Range(1, 300)]
    public int RetryAfterSeconds { get; set; } = DefaultRetryAfterSeconds;

    [Range(1, 300)]
    public int MemoryPressureRetryAfterSeconds { get; set; } = DefaultMemoryPressureRetryAfterSeconds;

    public int ResolveAcquireTimeoutMs(int operationDefaultMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(operationDefaultMs);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(operationDefaultMs, MaximumAcquireTimeoutMs);
        return _acquireTimeoutMs ?? operationDefaultMs;
    }

    public void Validate(List<string> failures)
    {
        ArgumentNullException.ThrowIfNull(failures);

        if (MaxConcurrentOperations is < 0 or > MaximumOperationLimit)
        {
            failures.Add($"HeavyWork.MaxConcurrentOperations must be between 0 and {MaximumOperationLimit}.");
        }

        if (MaxQueuedOperations is < 0 or > MaximumOperationLimit)
        {
            failures.Add($"HeavyWork.MaxQueuedOperations must be between 0 and {MaximumOperationLimit}.");
        }

        if (double.IsNaN(MemoryHighWaterMarkRatio)
            || double.IsInfinity(MemoryHighWaterMarkRatio)
            || MemoryHighWaterMarkRatio is < 0.5 or > 0.99)
        {
            failures.Add("HeavyWork.MemoryHighWaterMarkRatio must be between 0.5 and 0.99.");
        }

        if (AcquireTimeoutMs is < 0 or > MaximumAcquireTimeoutMs)
        {
            failures.Add("HeavyWork.AcquireTimeoutMs must be between 0 and 30000.");
        }

        if (RetryAfterSeconds is < 1 or > 300)
        {
            failures.Add("HeavyWork.RetryAfterSeconds must be between 1 and 300.");
        }

        if (MemoryPressureRetryAfterSeconds is < 1 or > 300)
        {
            failures.Add("HeavyWork.MemoryPressureRetryAfterSeconds must be between 1 and 300.");
        }
    }
}
