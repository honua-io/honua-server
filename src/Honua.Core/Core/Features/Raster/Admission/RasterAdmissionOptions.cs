// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;

namespace Honua.Core.Features.Raster.Admission;

public sealed class RasterAdmissionOptions
{
    public const string SectionName = "Limits:Raster";

    public const long DefaultMaxOutputCells = 16_777_216;
    public const int DefaultMaxSources = 64;
    public const int DefaultMaxBands = 256;
    public const long DefaultMaxDecodedBytes = 128L * 1024L * 1024L;
    public const long DefaultMaxDbReadBytes = 256L * 1024L * 1024L;
    public const long DefaultMaxObjectRangeBytes = 128L * 1024L * 1024L;
    public const int DefaultMaxRanges = 256;
    public const int DefaultMaxDurationMs = 30_000;
    public const int DefaultMaxConcurrentGlobal = 32;
    public const int DefaultMaxConcurrentPerTenant = 32;
    public const int DefaultConcurrencyRetryAfterSeconds = 2;

    [Range(1, 268_435_456)]
    public long MaxOutputCells { get; set; } = DefaultMaxOutputCells;

    [Range(1, 4_096)]
    public int MaxSources { get; set; } = DefaultMaxSources;

    [Range(1, 1_024)]
    public int MaxBands { get; set; } = DefaultMaxBands;

    [Range(1024, 2L * 1024L * 1024L * 1024L)]
    public long MaxDecodedBytes { get; set; } = DefaultMaxDecodedBytes;

    [Range(1024, 4L * 1024L * 1024L * 1024L)]
    public long MaxDbReadBytes { get; set; } = DefaultMaxDbReadBytes;

    [Range(1024, 2L * 1024L * 1024L * 1024L)]
    public long MaxObjectRangeBytes { get; set; } = DefaultMaxObjectRangeBytes;

    [Range(1, 16_384)]
    public int MaxRanges { get; set; } = DefaultMaxRanges;

    [Range(100, 300_000)]
    public int MaxDurationMs { get; set; } = DefaultMaxDurationMs;

    [Range(1, 1_024)]
    public int MaxConcurrentGlobal { get; set; } = DefaultMaxConcurrentGlobal;

    [Range(1, 1_024)]
    public int MaxConcurrentPerTenant { get; set; } = DefaultMaxConcurrentPerTenant;

    [Range(1, 300)]
    public int ConcurrencyRetryAfterSeconds { get; set; } = DefaultConcurrencyRetryAfterSeconds;

    public bool PromotionEnabled { get; set; } = true;

    public void Validate(List<string> failures)
    {
        ArgumentNullException.ThrowIfNull(failures);

        RequirePositive(MaxOutputCells, "Raster.MaxOutputCells", failures);
        RequirePositive(MaxSources, "Raster.MaxSources", failures);
        RequirePositive(MaxBands, "Raster.MaxBands", failures);
        RequirePositive(MaxDecodedBytes, "Raster.MaxDecodedBytes", failures);
        RequirePositive(MaxDbReadBytes, "Raster.MaxDbReadBytes", failures);
        RequirePositive(MaxObjectRangeBytes, "Raster.MaxObjectRangeBytes", failures);
        RequirePositive(MaxRanges, "Raster.MaxRanges", failures);
        RequirePositive(MaxDurationMs, "Raster.MaxDurationMs", failures);
        RequirePositive(MaxConcurrentGlobal, "Raster.MaxConcurrentGlobal", failures);
        RequirePositive(MaxConcurrentPerTenant, "Raster.MaxConcurrentPerTenant", failures);
        RequirePositive(ConcurrencyRetryAfterSeconds, "Raster.ConcurrencyRetryAfterSeconds", failures);

        if (MaxConcurrentPerTenant > 0 && MaxConcurrentGlobal > 0 && MaxConcurrentPerTenant > MaxConcurrentGlobal)
        {
            failures.Add("Raster.MaxConcurrentPerTenant must be less than or equal to Raster.MaxConcurrentGlobal.");
        }
    }

    private static void RequirePositive(long value, string name, List<string> failures)
    {
        if (value <= 0)
        {
            failures.Add($"{name} must be positive.");
        }
    }
}
