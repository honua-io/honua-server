// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Domain;

namespace Honua.Infrastructure.Scene;

internal sealed class SceneBudgetOptions
{
    public const string SectionName = SceneGenerationServerOptions.SectionName + ":Budgets";

    private const long Mebibyte = 1024L * 1024;

    private static readonly TimeSpan ShortestDuration = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan LongestDuration = TimeSpan.FromDays(1);

    // Covers a tile build that only notices its deadline at the next cancellation check.
    private static readonly TimeSpan LeaseGrace = TimeSpan.FromMinutes(5);

    public long MaxOutputBytes { get; set; } = 512 * Mebibyte;

    public int MaxOutputObjects { get; set; } = 10_000;

    public long MaxPointCount { get; set; } = 250_000_000;

    public TimeSpan MaxPreparationDuration { get; set; } = TimeSpan.FromMinutes(15);

    public TimeSpan MaxJobDuration { get; set; } = TimeSpan.FromMinutes(30);

    public int MaxRunningJobs { get; set; } = 4;

    public int MaxAdmittedJobs { get; set; } = 8;

    public long MaxAdmittedBytes { get; set; } = 512 * Mebibyte;

    public int MaxDeploymentJobs { get; set; } = 32;

    public long MaxDeploymentInFlightBytes { get; set; } = 2048 * Mebibyte;

    public long? MaxStoredBytes { get; set; }

    public long MaxSourceBytes => Math.Min(MaxAdmittedBytes, MaxDeploymentInFlightBytes);

    public bool IsValid()
        => MaxOutputBytes > 0
            && MaxOutputObjects > 0
            && MaxPointCount > 0
            && IsValidDuration(MaxPreparationDuration)
            && IsValidDuration(MaxJobDuration)
            && MaxRunningJobs > 0
            && MaxAdmittedJobs >= MaxRunningJobs
            && MaxAdmittedBytes > 0
            && MaxDeploymentJobs > 0
            && MaxDeploymentInFlightBytes > 0
            && MaxStoredBytes is null or > 0;

    public SceneLedgerLimits ToLedgerLimits() => new()
    {
        MaxJobs = MaxDeploymentJobs,
        MaxInFlightBytes = MaxDeploymentInFlightBytes,
        MaxStoredBytes = MaxStoredBytes,
        MaxJobDuration = MaxJobDuration,
        JobLease = (MaxPreparationDuration > MaxJobDuration ? MaxPreparationDuration : MaxJobDuration) + LeaseGrace,
    };

    private static bool IsValidDuration(TimeSpan duration)
        => duration >= ShortestDuration && duration <= LongestDuration;
}
