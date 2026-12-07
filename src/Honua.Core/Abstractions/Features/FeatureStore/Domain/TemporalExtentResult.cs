// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FeatureStore.Domain;

public readonly record struct TemporalExtentResult
{
    public DateTimeOffset? Start { get; init; }

    public DateTimeOffset? End { get; init; }

    public static TemporalExtentResult Create(DateTimeOffset? start, DateTimeOffset? end) => new()
    {
        Start = start,
        End = end
    };

    // Open-ended features (no end yet) reach up to their start, so the newest start can exceed the latest end.
    public static DateTimeOffset? LatestOf(TemporalExtentResult? startExtent, TemporalExtentResult? endExtent)
    {
        var latestStart = startExtent?.End;
        var latestEnd = endExtent?.End ?? endExtent?.Start;
        if (latestStart is null)
        {
            return latestEnd;
        }

        return latestEnd is null || latestStart >= latestEnd ? latestStart : latestEnd;
    }

    // Millisecond outputs round the maximum up: a floored maximum would exclude rows stored at sub-millisecond precision.
    public static DateTimeOffset CeilingToMillisecond(DateTimeOffset value)
    {
        var remainder = value.UtcTicks % TimeSpan.TicksPerMillisecond;
        var ticksToNextMillisecond = TimeSpan.TicksPerMillisecond - remainder;
        return remainder == 0 || DateTimeOffset.MaxValue.UtcTicks - value.UtcTicks < ticksToNextMillisecond
            ? value
            : value.AddTicks(ticksToNextMillisecond);
    }
}
