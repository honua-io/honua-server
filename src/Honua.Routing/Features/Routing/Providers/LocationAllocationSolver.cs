// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Routing.Features.Routing.Domain;

namespace Honua.Routing.Features.Routing.Providers;

internal static class LocationAllocationSolver
{
    public static LocationAllocationSolveResult Solve(
        LocationAllocationSolveRequest request,
        double[][] matrix,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(matrix);
        cancellationToken.ThrowIfCancellationRequested();

        var facilityCount = request.Facilities.Count;
        var demandCount = request.DemandPoints.Count;
        var toFind = request.ProblemType == LocationAllocationProblemType.MinimizeFacilities
            ? facilityCount
            : Math.Clamp(request.FacilitiesToFind, 1, Math.Max(1, facilityCount));
        var cutoff = request.ImpedanceCutoff;

        // Effective cost for a (facility, demand) pair after applying the cutoff:
        // pairs beyond the cutoff are treated as unreachable (Infinity).
        double Effective(int facility, int demand) => EffectiveCost(matrix[facility][demand], cutoff);

        var chosen = new List<int>();
        // best[demand] = current best effective cost to any already-chosen facility.
        var best = new double[demandCount];
        Array.Fill(best, double.PositiveInfinity);

        for (var pick = 0; pick < toFind; pick++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bestFacility = -1;
            var bestScore = ObjectiveScore.Minimum;

            for (var f = 0; f < facilityCount; f++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (chosen.Contains(f))
                {
                    continue;
                }

                var score = ScoreCandidate(request, new ScoringState(matrix, best), f);
                if (score.IsBetterThan(bestScore))
                {
                    bestScore = score;
                    bestFacility = f;
                }
            }

            if (bestFacility < 0 ||
                (request.ProblemType == LocationAllocationProblemType.MinimizeFacilities &&
                 bestScore.Primary <= 0))
            {
                break;
            }

            chosen.Add(bestFacility);

            // Update best[] with the newly chosen facility.
            for (var d = 0; d < demandCount; d++)
            {
                var candidateCost = Effective(bestFacility, d);
                if (candidateCost < best[d])
                {
                    best[d] = candidateCost;
                }
            }
        }

        chosen.Sort();

        // Materialize allocations from the final chosen set.
        var allocations = new List<DemandAllocation>(demandCount);
        double totalWeightedImpedance = 0;
        double totalWeightCovered = 0;
        for (var d = 0; d < demandCount; d++)
        {
            var weight = request.DemandPoints[d].Weight;
            var bestFacility = -1;
            var bestCost = double.PositiveInfinity;
            foreach (var f in chosen)
            {
                var c = Effective(f, d);
                if (c < bestCost)
                {
                    bestCost = c;
                    bestFacility = f;
                }
            }

            if (bestFacility >= 0 && !double.IsInfinity(bestCost))
            {
                allocations.Add(new DemandAllocation(d, bestFacility, weight, bestCost));
                totalWeightedImpedance += bestCost * weight;
                totalWeightCovered += weight;
            }
            else
            {
                allocations.Add(new DemandAllocation(d, -1, weight, double.PositiveInfinity));
            }
        }

        return new LocationAllocationSolveResult(
            chosen,
            allocations,
            totalWeightedImpedance,
            totalWeightCovered);
    }

    // Lexicographic objective score: prioritize newly served demand (or coverage count
    // for MinimizeFacilities) before impedance reduction, avoiding additive magic-constant
    // penalties that turn negative when network cost exceeds 1,000,000.
    private readonly record struct ObjectiveScore(double Primary, double Secondary)
    {
        public static ObjectiveScore Minimum => new(double.NegativeInfinity, double.NegativeInfinity);

        public bool IsBetterThan(ObjectiveScore other)
        {
            var primaryComparison = Primary.CompareTo(other.Primary);
            return primaryComparison > 0 || (primaryComparison == 0 && Secondary.CompareTo(other.Secondary) > 0);
        }
    }

    private readonly record struct ScoringState(double[][] Matrix, double[] Best);

    private static double EffectiveCost(double cost, double? cutoff)
    {
        if (double.IsNaN(cost) || double.IsInfinity(cost))
        {
            return double.PositiveInfinity;
        }

        return cutoff is { } cut && cost > cut ? double.PositiveInfinity : cost;
    }

    private static ObjectiveScore ScoreCandidate(
        LocationAllocationSolveRequest request,
        ScoringState state,
        int facility)
    {
        double primary = 0;
        double secondary = 0;
        for (var d = 0; d < request.DemandPoints.Count; d++)
        {
            var weight = request.DemandPoints[d].Weight;
            var candidateCost = EffectiveCost(state.Matrix[facility][d], request.ImpedanceCutoff);
            var currentBest = state.Best[d];
            if (request.ProblemType == LocationAllocationProblemType.MaximizeCoverage)
            {
                if (double.IsInfinity(currentBest) && !double.IsInfinity(candidateCost))
                {
                    primary += weight;
                }
            }
            else if (request.ProblemType == LocationAllocationProblemType.MinimizeFacilities)
            {
                if (double.IsInfinity(currentBest) && !double.IsInfinity(candidateCost))
                {
                    primary++;
                }
            }
            else if (!double.IsInfinity(candidateCost) && candidateCost < currentBest)
            {
                if (double.IsInfinity(currentBest))
                {
                    primary += weight;
                    secondary -= candidateCost * weight;
                }
                else
                {
                    secondary += (currentBest - candidateCost) * weight;
                }
            }
        }

        return new ObjectiveScore(primary, secondary);
    }
}
