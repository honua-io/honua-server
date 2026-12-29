// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Features.Raster.ZarrParser;

public static class CfTimeAxisIndexer
{
    private const double Epsilon = 1e-9;
    private const double MaxIndexTolerance = 1e-5;
    private const double TickRoundingTolerance = 100d;

    private readonly record struct TimeAxisRange(DateTimeOffset Start, DateTimeOffset End, int LastIndex)
    {
        public long TotalTicks => (End - Start).Ticks;
    }

    // An instant more than half a step outside the axis is rejected, and an interval that clamps to nothing is rejected.
    public static bool TryResolveTimeIndexRange(
        DateTimeOffset start,
        DateTimeOffset end,
        long stepCount,
        DateTimeOffset? reqStart,
        DateTimeOffset? reqEnd,
        out int lowInclusive,
        out int highInclusive,
        out string? error)
    {
        lowInclusive = 0;
        highInclusive = 0;
        error = null;

        if (stepCount < 1)
        {
            error = "The coverage time axis declares no samples; temporal subsetting is unavailable.";
            return false;
        }

        if (stepCount > int.MaxValue)
        {
            error = "The coverage time axis is too large for temporal subsetting.";
            return false;
        }

        var lastIndex = (int)(stepCount - 1);

        // Single-sample axis: the only addressable index is 0, located at `start`.
        if (stepCount == 1)
        {
            return ResolveSingleSampleAxis(start, reqStart, reqEnd, out lowInclusive, out highInclusive, out error);
        }

        var totalTicks = (end - start).Ticks;
        if (totalTicks <= 0)
        {
            error = "The coverage time axis is not evenly spaced or has unknown spacing; temporal subsetting is unavailable.";
            return false;
        }

        var axis = new TimeAxisRange(start, end, lastIndex);

        // Instant request: round to the nearest index.
        if (reqStart is { } instantStart && reqEnd is { } instantEnd && instantStart == instantEnd)
        {
            return ResolveInstant(axis, instantStart, out lowInclusive, out highInclusive, out error);
        }

        var interval = ResolveInterval(axis, reqStart, reqEnd);
        lowInclusive = interval.Low;
        highInclusive = interval.High;
        error = interval.Error;
        return interval.Ok;
    }

    private static (bool Ok, int Low, int High, string? Error) ResolveInterval(
        TimeAxisRange axis,
        DateTimeOffset? reqStart,
        DateTimeOffset? reqEnd)
    {
        if (reqStart is { } startBound && reqEnd is { } endBound && startBound > endBound)
        {
            return (false, 0, 0, "The requested datetime interval does not intersect the coverage time axis.");
        }

        var tolerance = IndexTolerance(axis);
        var lowBound = reqStart is { } t0
            ? Math.Ceiling(FractionalIndex(t0 - axis.Start, axis) - tolerance)
            : 0d;
        var highBound = reqEnd is { } t1
            ? Math.Floor(FractionalIndex(t1 - axis.Start, axis) + tolerance)
            : axis.LastIndex;

        if (!double.IsFinite(lowBound) || !double.IsFinite(highBound)
            || highBound < 0d || lowBound > axis.LastIndex || highBound < lowBound)
        {
            return (false, 0, 0, "The requested datetime interval does not intersect the coverage time axis.");
        }

        return (true, ClampToAxisIndex(lowBound, axis.LastIndex), ClampToAxisIndex(highBound, axis.LastIndex), null);
    }

    private static bool ResolveSingleSampleAxis(
        DateTimeOffset start,
        DateTimeOffset? reqStart,
        DateTimeOffset? reqEnd,
        out int lowInclusive,
        out int highInclusive,
        out string? error)
    {
        lowInclusive = 0;
        highInclusive = 0;
        error = null;

        // Open on both sides, or an interval/instant that brackets the only sample.
        var lowerOk = reqStart is not { } t0 || t0 <= start;
        var upperOk = reqEnd is not { } t1 || t1 >= start;
        if (lowerOk && upperOk)
        {
            return true;
        }

        error = "The requested datetime does not intersect the coverage time axis.";
        return false;
    }

    private static bool ResolveInstant(
        TimeAxisRange axis,
        DateTimeOffset instant,
        out int lowInclusive,
        out int highInclusive,
        out string? error)
    {
        lowInclusive = 0;
        highInclusive = 0;
        error = null;

        var halfStepTicks = (double)axis.TotalTicks / (2d * axis.LastIndex);
        var tooEarly = instant < axis.Start && (axis.Start - instant).Ticks > halfStepTicks;
        var tooLate = instant > axis.End && (instant - axis.End).Ticks > halfStepTicks;
        if (tooEarly || tooLate)
        {
            error = string.Create(
                CultureInfo.InvariantCulture,
                $"The requested datetime is outside the coverage time axis [{axis.Start:O}, {axis.End:O}].");
            return false;
        }

        var index = ClampToAxisIndex(Math.Round(FractionalIndex(instant - axis.Start, axis), MidpointRounding.AwayFromZero), axis.LastIndex);
        lowInclusive = index;
        highInclusive = index;
        return true;
    }

    private static double FractionalIndex(TimeSpan offset, TimeAxisRange axis)
        => ((double)offset.Ticks * axis.LastIndex) / axis.TotalTicks;

    private static double IndexTolerance(TimeAxisRange axis)
    {
        var stepTicks = (double)axis.TotalTicks / axis.LastIndex;
        return Math.Max(Epsilon, Math.Min(MaxIndexTolerance, TickRoundingTolerance / stepTicks));
    }

    private static int ClampToAxisIndex(double value, int lastIndex)
        => double.IsNaN(value) || value <= 0d ? 0 : value >= lastIndex ? lastIndex : (int)value;
}
