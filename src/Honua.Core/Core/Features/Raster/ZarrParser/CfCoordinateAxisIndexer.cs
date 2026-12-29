// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.ZarrParser;

public readonly record struct AxisIndexRangeResult(
    bool Succeeded,
    int LowInclusive,
    int HighInclusive,
    string? Error);

public static class CfCoordinateAxisIndexer
{
    public static AxisIndexRangeResult ResolveIndexRange(
        ZarrAxis axis,
        double? reqLow,
        double? reqHigh)
    {
        ArgumentNullException.ThrowIfNull(axis);

        if (!TryValidateAxisAndBounds(axis, reqLow, reqHigh, out var error))
        {
            return new AxisIndexRangeResult(false, 0, 0, error);
        }

        int lowInclusive;
        int highInclusive;
        var ok = axis.Coordinates is { Length: > 0 } coords
            ? ResolveExplicit(axis, coords, reqLow, reqHigh, out lowInclusive, out highInclusive, out error)
            : ResolveEvenlySpaced(axis, reqLow, reqHigh, out lowInclusive, out highInclusive, out error);
        return new AxisIndexRangeResult(ok, lowInclusive, highInclusive, error);
    }

    private static bool TryValidateAxisAndBounds(
        ZarrAxis axis,
        double? reqLow,
        double? reqHigh,
        out string? error)
    {
        error = null;

        if (axis.Count < 1)
        {
            error = $"The coverage axis '{axis.Name}' declares no samples; subsetting is unavailable.";
            return false;
        }

        if (axis.Count > int.MaxValue)
        {
            error = $"The coverage axis '{axis.Name}' is too large for subsetting.";
            return false;
        }

        if ((reqLow is { } lowVal && !double.IsFinite(lowVal))
            || (reqHigh is { } highVal && !double.IsFinite(highVal)))
        {
            error = $"Subset bounds for axis '{axis.Name}' must be finite.";
            return false;
        }

        if ((reqLow is { } rl && reqHigh is { } rh && rl > rh)
            || (axis.Coordinates is not { Length: > 0 } && (!double.IsFinite(axis.Start) || (axis.Count > 1 && !double.IsFinite(axis.End)))))
        {
            error = reqLow is { } rlCheck && reqHigh is { } rhCheck && rlCheck > rhCheck
                ? $"Subset bounds for axis '{axis.Name}' must satisfy low <= high."
                : $"The coverage axis '{axis.Name}' has non-finite bounds; subsetting is unavailable.";
            return false;
        }

        return true;
    }

    private static bool ResolveEvenlySpaced(
        ZarrAxis axis,
        double? reqLow,
        double? reqHigh,
        out int lowInclusive,
        out int highInclusive,
        out string? error)
    {
        lowInclusive = 0;
        highInclusive = 0;
        error = null;

        var lastIndex = (int)(axis.Count - 1);

        // Single-sample axis: index 0 is the only addressable sample, at `start`.
        if (axis.Count == 1)
        {
            var lowerOk = reqLow is not { } lo || lo <= axis.Start;
            var upperOk = reqHigh is not { } hi || hi >= axis.Start;
            if ((reqLow is null && reqHigh is null) || (lowerOk && upperOk) || IsInstant(reqLow, reqHigh))
            {
                // An instant that lands on the only sample (within tolerance) is accepted below;
                // otherwise the bracket test above governs.
                if (IsInstant(reqLow, reqHigh) && reqLow is { } instant && Math.Abs(instant - axis.Start) > Tolerance(Math.Abs(axis.Start)))
                {
                    error = OutsideError(axis, axis.Start, axis.Start);
                    return false;
                }
                return true;
            }

            error = OutsideError(axis, axis.Start, axis.Start);
            return false;
        }

        var step = (axis.End - axis.Start) / (axis.Count - 1);
        // Use the same magnitude-relative tolerance as the rest of this file
        // (see Tolerance below) rather than an exact zero test, so an axis
        // whose bounds are numerically indistinguishable at this coordinate
        // scale is treated as degenerate consistently with the instant/bound
        // comparisons elsewhere in this method.
        if (Math.Abs(step) <= Tolerance(Math.Max(Math.Abs(axis.Start), Math.Abs(axis.End)))
            || double.IsNaN(step) || double.IsInfinity(step))
        {
            error = $"The coverage axis '{axis.Name}' is not evenly spaced or has unknown spacing; subsetting is unavailable.";
            return false;
        }

        var ascending = step > 0;
        var min = ascending ? axis.Start : axis.End;
        var max = ascending ? axis.End : axis.Start;
        var absStep = Math.Abs(step);

        // Instant request: round to the nearest index along the axis direction.
        if (IsInstant(reqLow, reqHigh) && reqLow is { } v)
        {
            var halfStep = absStep / 2;
            if (v < min - halfStep - Tolerance(Math.Abs(min)) || v > max + halfStep + Tolerance(Math.Abs(max)))
            {
                error = OutsideError(axis, min, max);
                return false;
            }

            var idx = (int)Math.Round((v - axis.Start) / step, MidpointRounding.AwayFromZero);
            idx = Math.Clamp(idx, 0, lastIndex);
            lowInclusive = idx;
            highInclusive = idx;
            return true;
        }

        // Interval request. Map the requested coordinate bounds onto fractional
        // indices, then take ceil(low)/floor(high) in axis-index space.
        double lowIndexFractional = reqLow is { } reqLowVal
            ? FractionalIndex(reqLowVal, axis, step)
            : 0;
        double highIndexFractional = reqHigh is { } reqHighVal
            ? FractionalIndex(reqHighVal, axis, step)
            : lastIndex;

        // For a descending axis, increasing coordinate maps to decreasing index, so
        // the requested low coordinate corresponds to the high index and vice versa.
        var loIdx = ascending ? lowIndexFractional : highIndexFractional;
        var hiIdx = ascending ? highIndexFractional : lowIndexFractional;

        var lowBound = Math.Ceiling(loIdx - Epsilon);
        var highBound = Math.Floor(hiIdx + Epsilon);

        if (!double.IsFinite(lowBound) || !double.IsFinite(highBound)
            || highBound < 0d || lowBound > lastIndex || highBound < lowBound)
        {
            error = $"The requested subset on axis '{axis.Name}' does not intersect the coverage axis [{Fmt(min)}, {Fmt(max)}].";
            return false;
        }

        lowInclusive = ClampToAxisIndex(lowBound, lastIndex);
        highInclusive = ClampToAxisIndex(highBound, lastIndex);
        return true;
    }

    private static double FractionalIndex(double value, ZarrAxis axis, double step)
    {
        var raw = (value - axis.Start) / step;
        if (double.IsFinite(raw))
        {
            return raw;
        }

        var valueSign = value >= axis.Start ? 1 : -1;
        var stepSign = step >= 0 ? 1 : -1;
        return valueSign * stepSign > 0 ? axis.Count : -1d;
    }

    private static int ClampToAxisIndex(double value, int lastIndex)
        => double.IsNaN(value) || value <= 0d ? 0 : value >= lastIndex ? lastIndex : (int)value;

    private static bool ResolveExplicit(
        ZarrAxis axis,
        double[] coords,
        double? reqLow,
        double? reqHigh,
        out int lowInclusive,
        out int highInclusive,
        out string? error)
    {
        lowInclusive = 0;
        highInclusive = 0;
        error = null;

        if (coords.Length != axis.Count)
        {
            error = $"The coverage axis '{axis.Name}' has an inconsistent coordinate array; subsetting is unavailable.";
            return false;
        }

        foreach (var c in coords)
        {
            if (!double.IsFinite(c))
            {
                error = $"The coverage axis '{axis.Name}' contains non-finite coordinate values; subsetting is unavailable.";
                return false;
            }
        }

        // Determine monotonic direction. A non-monotonic coordinate array is rejected
        // so that range subsetting is unambiguous.
        var ascending = true;
        var descending = true;
        for (var i = 1; i < coords.Length; i++)
        {
            if (coords[i] <= coords[i - 1])
            {
                ascending = false;
            }
            if (coords[i] >= coords[i - 1])
            {
                descending = false;
            }
        }

        if (coords.Length > 1 && !ascending && !descending)
        {
            error = $"The coverage axis '{axis.Name}' coordinate values are not monotonic; subsetting is unavailable.";
            return false;
        }

        var min = double.PositiveInfinity;
        var max = double.NegativeInfinity;
        foreach (var c in coords)
        {
            if (c < min) min = c;
            if (c > max) max = c;
        }

        // Instant request: nearest sample within half the local spacing.
        if (IsInstant(reqLow, reqHigh) && reqLow is { } v)
        {
            var nearest = 0;
            var bestDist = double.PositiveInfinity;
            for (var i = 0; i < coords.Length; i++)
            {
                var d = Math.Abs(coords[i] - v);
                if (d < bestDist)
                {
                    bestDist = d;
                    nearest = i;
                }
            }

            var localStep = coords.Length > 1 ? NearestLocalSpacing(coords, nearest) : Tolerance(Math.Abs(coords[0]));
            if (bestDist > (localStep / 2) + Tolerance(Math.Abs(coords[nearest])))
            {
                error = OutsideError(axis, min, max);
                return false;
            }

            lowInclusive = nearest;
            highInclusive = nearest;
            return true;
        }

        // Interval request: every sample whose coordinate lies within the requested span.
        var lo = reqLow ?? double.NegativeInfinity;
        var hi = reqHigh ?? double.PositiveInfinity;
        var tol = Tolerance(Math.Max(Math.Abs(min), Math.Abs(max)));

        var first = -1;
        var last = -1;
        for (var i = 0; i < coords.Length; i++)
        {
            if (coords[i] >= lo - tol && coords[i] <= hi + tol)
            {
                if (first < 0)
                {
                    first = i;
                }
                last = i;
            }
        }

        if (first < 0)
        {
            error = $"The requested subset on axis '{axis.Name}' does not intersect the coverage axis [{Fmt(min)}, {Fmt(max)}].";
            return false;
        }

        // Indices are contiguous because the coordinate array is monotonic.
        lowInclusive = first;
        highInclusive = last;
        return true;
    }

    private static double NearestLocalSpacing(double[] coords, int index)
    {
        double? left = index > 0 ? Math.Abs(coords[index] - coords[index - 1]) : null;
        double? right = index < coords.Length - 1 ? Math.Abs(coords[index + 1] - coords[index]) : null;
        if (left is { } l && right is { } r)
        {
            return Math.Min(l, r);
        }
        return left ?? right ?? 0;
    }

    private static bool IsInstant(double? low, double? high)
        => low is { } l && high is { } h && Math.Abs(l - h) <= Tolerance(Math.Max(Math.Abs(l), Math.Abs(h)));

    private static double Tolerance(double magnitude)
        => Math.Max(1e-9, magnitude * 1e-9);

    private const double Epsilon = 1e-9;

    private static string OutsideError(ZarrAxis axis, double min, double max)
        => $"The requested coordinate is outside the coverage axis '{axis.Name}' [{Fmt(min)}, {Fmt(max)}].";

    private static string Fmt(double value)
        => value.ToString("G", CultureInfo.InvariantCulture);
}
