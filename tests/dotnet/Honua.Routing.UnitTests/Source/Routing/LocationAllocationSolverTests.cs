// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Xunit;

namespace Honua.Server.Tests.Routing;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class LocationAllocationSolverTests
{
    private static LocationAllocationSolveRequest Request(
        int facilityCount,
        IReadOnlyList<double> demandWeights,
        LocationAllocationProblemType problemType,
        int facilitiesToFind,
        double? cutoff = null)
    {
        var facilities = Enumerable.Range(0, facilityCount).Select(_ => new RoutePoint(0, 0)).ToList();
        var demand = demandWeights.Select(w => new DemandPoint(new RoutePoint(0, 0), w)).ToList();
        return new LocationAllocationSolveRequest(facilities, demand, problemType, facilitiesToFind, cutoff);
    }

    [Fact]
    public void Solve_MinimizeImpedance_PicksFacilityClosestToWeightedDemand()
    {
        // Two candidate facilities, three demand points.
        // matrix[facility][demand]: facility 1 is much closer to the heavy demand.
        var matrix = new[]
        {
            new[] { 10.0, 10.0, 10.0 }, // facility 0
            new[] { 1.0, 1.0, 1.0 },    // facility 1
        };
        var request = Request(2, [5, 5, 5], LocationAllocationProblemType.MinimizeImpedance, facilitiesToFind: 1);

        var result = LocationAllocationSolver.Solve(request, matrix);

        result.ChosenFacilityIds.Should().ContainSingle().Which.Should().Be(1);
        result.Allocations.Should().OnlyContain(a => a.AllocatedFacilityId == 1);
        result.TotalWeightCovered.Should().Be(15);
    }

    [Fact]
    public void Solve_MaximizeCoverage_PicksFacilityCoveringMostWeightWithinCutoff()
    {
        // Facility 0 covers demands 0,1 within the cutoff; facility 1 covers only 2.
        var matrix = new[]
        {
            new[] { 5.0, 5.0, 100.0 }, // facility 0 -> covers d0,d1
            new[] { 100.0, 100.0, 5.0 }, // facility 1 -> covers d2
        };
        var request = Request(2, [3, 3, 1], LocationAllocationProblemType.MaximizeCoverage, facilitiesToFind: 1, cutoff: 10);

        var result = LocationAllocationSolver.Solve(request, matrix);

        // Facility 0 covers weight 6 vs facility 1's weight 1, so it is chosen.
        result.ChosenFacilityIds.Should().ContainSingle().Which.Should().Be(0);
        result.TotalWeightCovered.Should().Be(6);
    }

    [Fact]
    public void Solve_RespectsCutoff_LeavesUnreachableDemandUnallocated()
    {
        var matrix = new[]
        {
            new[] { 5.0, 50.0 }, // demand 1 is beyond the cutoff
        };
        var request = Request(1, [1, 1], LocationAllocationProblemType.MinimizeImpedance, facilitiesToFind: 1, cutoff: 10);

        var result = LocationAllocationSolver.Solve(request, matrix);

        result.Allocations[0].AllocatedFacilityId.Should().Be(0);
        result.Allocations[1].AllocatedFacilityId.Should().Be(-1);
        result.TotalWeightCovered.Should().Be(1);
    }

    [Fact]
    public void Solve_MinimizeFacilities_GreedilyCoversAllReachableDemandWithFewestObservedPicks()
    {
        // Facility 0 covers demands 0 and 1; facility 1 covers demand 2. Facility 2
        // covers only demand 0, so the deterministic greedy set-cover picks 0 then 1.
        var matrix = new[]
        {
            new[] { 2.0, 3.0, 100.0 },
            new[] { 100.0, 100.0, 2.0 },
            new[] { 1.0, 100.0, 100.0 },
        };
        var request = Request(
            3,
            [1, 1, 1],
            LocationAllocationProblemType.MinimizeFacilities,
            facilitiesToFind: 1,
            cutoff: 10);

        var result = LocationAllocationSolver.Solve(request, matrix);

        result.ChosenFacilityIds.Should().Equal(0, 1);
        result.Allocations.Should().OnlyContain(allocation => allocation.AllocatedFacilityId >= 0);
        result.TotalWeightCovered.Should().Be(3);
    }

    [Fact]
    public void Solve_MinimizeFacilities_StopsWhenRemainingDemandIsUnreachable()
    {
        var matrix = new[]
        {
            new[] { 2.0, double.PositiveInfinity },
            new[] { 3.0, double.PositiveInfinity },
        };
        var request = Request(
            2,
            [1, 1],
            LocationAllocationProblemType.MinimizeFacilities,
            facilitiesToFind: 1,
            cutoff: 10);

        var result = LocationAllocationSolver.Solve(request, matrix);

        result.ChosenFacilityIds.Should().ContainSingle().Which.Should().Be(0);
        result.Allocations[1].AllocatedFacilityId.Should().Be(-1);
    }

    [Fact]
    public void Solve_MinimizeImpedance_PrefersServingLargeCostDemandOverEmptyFacility()
    {
        var matrix = new[]
        {
            new[] { 2_000_000.0 },
            new[] { double.PositiveInfinity },
        };
        var request = Request(2, [1.0], LocationAllocationProblemType.MinimizeImpedance, facilitiesToFind: 1);

        var result = LocationAllocationSolver.Solve(request, matrix);

        result.ChosenFacilityIds.Should().ContainSingle().Which.Should().Be(0);
        result.Allocations.Should().ContainSingle().Which.AllocatedFacilityId.Should().Be(0);
        result.TotalWeightCovered.Should().Be(1.0);
        result.TotalWeightedImpedance.Should().Be(2_000_000.0);
    }

    [Fact]
    public void Solve_MinimizeImpedance_PrefersServingUnservedDemandOverImprovingHeavyServedDemand()
    {
        // Pick 1 chooses facility 0 (covers demand 0 weight 100 and demand 2 weight 1000).
        // Pick 2 compares facility 1 (improves demand 0 by 2,500,000 weighted impedance, > 1,000,000 penalty)
        // against facility 2 (newly serves unserved demand 1 weight 1 at cost 10).
        var matrix = new[]
        {
            new[] { 30_000.0, double.PositiveInfinity, 1.0 },
            new[] { 5_000.0, double.PositiveInfinity, double.PositiveInfinity },
            new[] { double.PositiveInfinity, 10.0, double.PositiveInfinity },
        };
        var request = Request(3, [100.0, 1.0, 1000.0], LocationAllocationProblemType.MinimizeImpedance, facilitiesToFind: 2);

        var result = LocationAllocationSolver.Solve(request, matrix);

        result.ChosenFacilityIds.Should().Equal(0, 2);
        result.TotalWeightCovered.Should().Be(1101.0);
    }

    [Fact]
    public void Solve_CancelledRequest_ThrowsBeforeOptimization()
    {
        var request = Request(
            1,
            [1],
            LocationAllocationProblemType.MinimizeFacilities,
            facilitiesToFind: 1,
            cutoff: 10);
        var matrix = new[] { new[] { 1.0 } };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var act = () => LocationAllocationSolver.Solve(request, matrix, cancellation.Token);

        act.Should().Throw<OperationCanceledException>();
    }
}
