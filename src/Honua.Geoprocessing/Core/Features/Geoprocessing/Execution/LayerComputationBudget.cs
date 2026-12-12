// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Numerics;
using Honua.Core.Features.ControlPlane.Abstractions;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal static class LayerComputationBudget
{
    // The same admission repeats the bounded work the limit exists to cap, so the caller resubmits a narrower job instead of retrying.
    internal static JobExecutionResult Refusal(string message)
        => JobExecutionResult.Failed(message) with { IsRetryable = false };

    internal static long CountVertices(IEnumerable<IFeature> features)
        => features.Sum(feature => (long)(feature.Geometry?.NumPoints ?? 0));

    // Cascaded union, topology-preserving simplification, buffering and STR-tree indexed joins
    // all sort or index their vertices, so their work grows as n * log2(n). Pathological overlap
    // that defeats the index is bounded by MaxLayerVertices, which caps the input of any single
    // topology call; MaxLayerExecutionSeconds is checked between calls, not inside one.
    internal static long EstimateTopologyWork(long vertices)
    {
        if (vertices <= 1)
        {
            return Math.Max(vertices, 0);
        }

        var log2 = CeilingLog2(vertices);
        return vertices > long.MaxValue / log2 ? long.MaxValue : vertices * log2;
    }

    internal static void EnsureTopologyWork(long vertices, long maxWork)
    {
        var work = EstimateTopologyWork(vertices);
        if (work > maxWork)
        {
            throw new TransformInputException(
                $"managed topology over {vertices} vertices needs an estimated {work} work units " +
                $"(vertices x log2(vertices)), which exceeds Geoprocessing:Executors:MaxTopologyWork={maxWork}; " +
                "stopped before computation. Narrow the selection or simplify the input, then resubmit. " +
                "Raise this limit only after qualifying the worker's memory and execution time.");
        }
    }

    private static long CeilingLog2(long value) => BitOperations.Log2((ulong)(value - 1)) + 1;
}
