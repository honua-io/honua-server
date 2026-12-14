// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Routing.Features.Routing.Domain;

public static class RoutingSolveBudget
{
    public static long MatrixPairCount(int leftCount, int rightCount)
    {
        if (leftCount <= 0 || rightCount <= 0)
        {
            return 0L;
        }

        return (long)leftCount * rightCount;
    }

    public static int RankedPairCount(int leftCount, int rightCount, int? targetCount)
    {
        _ = targetCount;
        var pairs = MatrixPairCount(leftCount, rightCount);
        return pairs > int.MaxValue ? int.MaxValue : (int)pairs;
    }

    public static void Ensure(long pairCount, int maxSolvePairs, string operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSolvePairs);

        if (pairCount > maxSolvePairs)
        {
            throw new RoutingSolveBudgetExceededException(
                $"{operation} would solve {pairCount} pairs, which exceeds the maximum of {maxSolvePairs}.");
        }
    }

    public static void Ensure(int pairCount, int maxSolvePairs, string operation)
        => Ensure((long)pairCount, maxSolvePairs, operation);

    public static void EnsureSnappedPointCount(int pointCount, int maxPoints, string operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPoints);

        if (pointCount > maxPoints)
        {
            throw new RoutingSolveBudgetExceededException(
                $"{operation} would snap {pointCount} points, which exceeds the maximum of {maxPoints}.");
        }
    }
}

public sealed class RoutingSolveBudgetExceededException(string message) : Exception(message);
