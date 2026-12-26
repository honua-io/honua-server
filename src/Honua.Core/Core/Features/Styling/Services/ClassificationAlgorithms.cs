// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Styling.Services;

internal static class ClassificationAlgorithms
{
    public static double[] EqualInterval(double min, double max, int classCount)
    {
        if (classCount < 2)
            return [max];

        if (!double.IsFinite(min) || !double.IsFinite(max))
            return [];

        if (Math.Abs((max * 0.5d) - (min * 0.5d)) <= double.Epsilon)
            return Enumerable.Repeat(max, classCount - 1).ToArray();

        var breaks = new double[classCount - 1];
        for (var i = 0; i < breaks.Length; i++)
        {
            var fraction = (double)(i + 1) / classCount;
            breaks[i] = Lerp(min, max, fraction);
        }

        return breaks;
    }

    public static double[] Quantile(ReadOnlySpan<double> sortedValues, int classCount)
    {
        if (sortedValues.Length == 0 || classCount < 2)
            return [];

        var breaks = new List<double>(classCount - 1);
        for (var i = 1; i < classCount; i++)
        {
            var position = (double)i / classCount * (sortedValues.Length - 1);
            var lower = (int)Math.Floor(position);
            var upper = Math.Min(lower + 1, sortedValues.Length - 1);
            var fraction = position - lower;

            var value = Lerp(sortedValues[lower], sortedValues[upper], fraction);
            if (breaks.Count == 0 || value > breaks[^1])
            {
                breaks.Add(value);
            }
        }

        return [.. breaks];
    }

    public static double[] NaturalBreaks(ReadOnlySpan<double> values, int classCount)
    {
        if (values.Length == 0 || classCount < 2)
            return [];

        var sorted = CopySortedFinite(values);
        if (sorted.Length == 0)
            return [];

        if (sorted[0] >= sorted[^1] - double.Epsilon)
            return EqualInterval(sorted[0], sorted[^1], classCount);

        var k = Math.Min(classCount, sorted.Length);
        if (k < 2)
            return [sorted[^1]];

        var classIndex = ComputeJenksClassIndices(sorted, k);
        return BuildJenksBreaks(sorted, classIndex, k);
    }

    private static double Lerp(double start, double end, double fraction)
        => (start * (1d - fraction)) + (end * fraction);

    private static double[] CopySortedFinite(ReadOnlySpan<double> values)
    {
        var list = new List<double>(values.Length);
        foreach (var value in values)
        {
            if (double.IsFinite(value))
            {
                list.Add(value);
            }
        }

        list.Sort();
        return list.ToArray();
    }

    private static int[,] ComputeJenksClassIndices(double[] sorted, int k)
    {
        var n = sorted.Length;
        var origin = (sorted[0] * 0.5d) + (sorted[^1] * 0.5d);
        var halfSpan = (sorted[^1] * 0.5d) - (sorted[0] * 0.5d);
        var scale = double.IsFinite(halfSpan) && halfSpan > 0d
            ? halfSpan
            : Math.Max(Math.Abs(sorted[0]), Math.Abs(sorted[^1]));
        var ssd = new double[n + 1, k + 1];
        var classIndex = new int[n + 1, k + 1];
        InitializeSsd(ssd, n, k);

        var sums = BuildCumulativeSums(sorted, origin, scale);
        for (var i = 1; i <= n; i++)
        {
            var mean = sums.CumSum[i] / i;
            ssd[i, 1] = Math.Max(0d, sums.CumSqSum[i] - (sums.CumSum[i] * mean));
        }

        FillJenksMatrix(new JenksWorkspace(sums, ssd, classIndex));
        return classIndex;
    }

    private readonly record struct JenksSums(double[] CumSum, double[] CumSqSum);

    private readonly record struct JenksWorkspace(JenksSums Sums, double[,] Ssd, int[,] ClassIndex);

    private static void InitializeSsd(double[,] ssd, int n, int k)
    {
        for (var i = 0; i <= n; i++)
        {
            for (var j = 0; j <= k; j++)
            {
                ssd[i, j] = double.MaxValue;
            }
        }

        ssd[0, 0] = 0;
    }

    private static JenksSums BuildCumulativeSums(double[] sorted, double origin, double scale)
    {
        var n = sorted.Length;
        var cumSum = new double[n + 1];
        var cumSqSum = new double[n + 1];
        for (var i = 0; i < n; i++)
        {
            var normalized = scale > 0d ? (sorted[i] - origin) / scale : 0d;
            cumSum[i + 1] = cumSum[i] + normalized;
            cumSqSum[i + 1] = cumSqSum[i] + (normalized * normalized);
        }

        return new JenksSums(cumSum, cumSqSum);
    }

    private static void FillJenksMatrix(JenksWorkspace state)
    {
        var n = state.Sums.CumSum.Length - 1;
        var k = state.Ssd.GetLength(1) - 1;
        for (var j = 2; j <= k; j++)
        {
            for (var i = j; i <= n; i++)
            {
                UpdateBestSplit(i, j, state);
            }
        }
    }

    private static void UpdateBestSplit(int i, int j, JenksWorkspace state)
    {
        for (var m = j - 1; m < i; m++)
        {
            var count = i - m;
            var sum = state.Sums.CumSum[i] - state.Sums.CumSum[m];
            var sqSum = state.Sums.CumSqSum[i] - state.Sums.CumSqSum[m];
            var variance = Math.Max(0d, sqSum - (sum * (sum / count)));
            var cost = state.Ssd[m, j - 1] + variance;
            if (cost < state.Ssd[i, j])
            {
                state.Ssd[i, j] = cost;
                state.ClassIndex[i, j] = m;
            }
        }
    }

    private static double[] BuildJenksBreaks(double[] sorted, int[,] classIndex, int k)
    {
        var n = sorted.Length;
        var breakIndices = new int[k - 1];
        var idx = n;
        for (var j = k; j > 1; j--)
        {
            var ci = classIndex[idx, j];
            breakIndices[j - 2] = ci;
            idx = ci;
        }

        var breaks = new double[k - 1];
        for (var i = 0; i < breaks.Length; i++)
        {
            var bi = breakIndices[i];
            breaks[i] = bi > 0 && bi < n
                ? (sorted[bi - 1] * 0.5d) + (sorted[bi] * 0.5d)
                : sorted[Math.Max(0, bi)];
        }

        return breaks;
    }
}
