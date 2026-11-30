// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Raster.Admission;

public enum RasterSurface
{
    ImageServer = 0,
    Wms = 1,
    OgcCoverages = 2,
    Wcs = 3,
    Cog = 4,
    Zarr = 5,
    Elevation = 6
}

public enum RasterAdmissionOutcome
{
    Admitted = 0,
    Reject = 1,
    Promote = 2,
    ConcurrencyLimited = 3
}

public sealed record RasterWorkEstimate
{
    public required RasterSurface Surface { get; init; }

    public required string Operation { get; init; }

    public long OutputCells { get; init; }

    public int Sources { get; init; } = 1;

    public int Bands { get; init; } = 1;

    public long DecodedBytes { get; init; }

    public long DbReadBytes { get; init; }

    public long ObjectRangeBytes { get; init; }

    public int RangeCount { get; init; }

    public string? TenantId { get; init; }

    public bool AsyncRequested { get; init; }

    public string? PromotionProcessId { get; init; }
}

public sealed record RasterAdmissionLimitBreach(
    string Dimension,
    long Requested,
    long Limit);

public sealed record RasterPromotionSpec(
    string ProcessId,
    string SubmitUrl,
    string Guidance)
{
    public static string BuildExecutionUrl(string processId)
        => $"/ogc/processes/processes/{Uri.EscapeDataString(processId)}/execution";
}

public sealed record RasterAdmissionDecision : IDisposable
{
    public required RasterAdmissionOutcome Outcome { get; init; }

    public required int StatusCode { get; init; }

    public required RasterSurface Surface { get; init; }

    public required string Operation { get; init; }

    public string? Reason { get; init; }

    public RasterAdmissionLimitBreach? Breach { get; init; }

    public int? RetryAfterSeconds { get; init; }

    public RasterPromotionSpec? Promotion { get; init; }

    public IDisposable? Lease { get; init; }

    public bool IsAdmitted => Outcome == RasterAdmissionOutcome.Admitted;

    public void Dispose() => Lease?.Dispose();
}

public sealed class RasterAdmissionRejectedException : Exception
{
    public RasterAdmissionRejectedException(RasterAdmissionDecision decision)
        : base(decision?.Reason ?? "Raster request exceeded admission budget.")
    {
        Decision = decision ?? throw new ArgumentNullException(nameof(decision));
    }

    public RasterAdmissionDecision Decision { get; }
}
