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
    public const int DefaultMaxConcurrentPerTenant = 8;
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

        if (MaxOutputCells <= 0)
        {
            failures.Add("Raster.MaxOutputCells must be positive.");
        }

        if (MaxSources <= 0)
        {
            failures.Add("Raster.MaxSources must be positive.");
        }

        if (MaxBands <= 0)
        {
            failures.Add("Raster.MaxBands must be positive.");
        }

        if (MaxDecodedBytes <= 0)
        {
            failures.Add("Raster.MaxDecodedBytes must be positive.");
        }

        if (MaxDbReadBytes <= 0)
        {
            failures.Add("Raster.MaxDbReadBytes must be positive.");
        }

        if (MaxObjectRangeBytes <= 0)
        {
            failures.Add("Raster.MaxObjectRangeBytes must be positive.");
        }

        if (MaxRanges <= 0)
        {
            failures.Add("Raster.MaxRanges must be positive.");
        }

        if (MaxDurationMs <= 0)
        {
            failures.Add("Raster.MaxDurationMs must be positive.");
        }

        if (MaxConcurrentGlobal <= 0)
        {
            failures.Add("Raster.MaxConcurrentGlobal must be positive.");
        }

        if (MaxConcurrentPerTenant <= 0)
        {
            failures.Add("Raster.MaxConcurrentPerTenant must be positive.");
        }
        else if (MaxConcurrentPerTenant > MaxConcurrentGlobal)
        {
            failures.Add("Raster.MaxConcurrentPerTenant must be less than or equal to Raster.MaxConcurrentGlobal.");
        }

        if (ConcurrencyRetryAfterSeconds <= 0)
        {
            failures.Add("Raster.ConcurrencyRetryAfterSeconds must be positive.");
        }
    }
}
