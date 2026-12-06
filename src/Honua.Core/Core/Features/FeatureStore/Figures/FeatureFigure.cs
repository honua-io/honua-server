// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FeatureStore.Figures;

public enum FeatureFigureKind
{
    Count,
    Sum,
    Mean,
    Min,
    Max,
    Distinct,
    GroupedCount,
    Histogram,
}

public enum FeatureFigureOrder
{
    CountDescending,
    CountAscending,
    ValueAscending,
    ValueDescending,
}

public sealed record FeatureFigureRequest(string Name, FeatureFigureKind Kind)
{
    public string? Field { get; init; }

    public int? Limit { get; init; }

    public FeatureFigureOrder? Order { get; init; }

    public int? Bins { get; init; }

    public double? Min { get; init; }

    public double? Max { get; init; }
}

public sealed record FeatureFigureLimits(int MaxFigures, int MaxGroups, int MaxHistogramBins)
{
    public const int DefaultGroups = 25;

    public const int DefaultHistogramBins = 10;
}

public sealed record FeatureFigureGroup(object? Value, long Count);

public sealed record FeatureFigureBin(double Min, double Max, long Count);

public sealed record FeatureFigureError(string Code, string Message);

public static class FeatureFigureErrorCodes
{
    public const string InvalidFigure = "invalid-figure";

    public const string FieldNotFound = "field-not-found";

    public const string FieldTypeUnsupported = "field-type-unsupported";

    public const string FieldRestricted = "field-restricted";

    public const string Unsupported = "unsupported";

    public const string Failed = "figure-failed";
}

public abstract record FeatureFigureOutcome(string Name, FeatureFigureKind Kind);

public sealed record ScalarFigureOutcome(string Name, FeatureFigureKind Kind, object? Value)
    : FeatureFigureOutcome(Name, Kind);

public sealed record GroupedFigureOutcome(string Name, IReadOnlyList<FeatureFigureGroup> Groups)
    : FeatureFigureOutcome(Name, FeatureFigureKind.GroupedCount)
{
    // More groups matched than the limit returned.
    public bool Truncated { get; init; }

    // Matching features in the groups past the limit; the groups plus this equal the count figure.
    public long OtherCount { get; init; }
}

public sealed record DistinctFigureOutcome(string Name, IReadOnlyList<object?> Values)
    : FeatureFigureOutcome(Name, FeatureFigureKind.Distinct)
{
    // More values matched than the limit returned.
    public bool Truncated { get; init; }
}

public sealed record HistogramFigureOutcome(string Name, IReadOnlyList<FeatureFigureBin> Bins)
    : FeatureFigureOutcome(Name, FeatureFigureKind.Histogram);

public sealed record FailedFigureOutcome(string Name, FeatureFigureKind Kind, FeatureFigureError Error)
    : FeatureFigureOutcome(Name, Kind)
{
    // Kept for server-side logging; it never reaches the client.
    public Exception? Cause { get; init; }
}
