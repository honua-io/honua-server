// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.GeoServices.NAServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Protocols.GeoServices.UnitTests.NAServer;

[Protocol(TestProtocols.NAServer)]
public sealed class NAServerFiniteValidationWave4Tests
{
    [UnitTheory]
    [Operation(Operations.Directions)]
    [InlineData("NaN,0;0,0")]
    [InlineData("Infinity,0;0,0")]
    [InlineData("-Infinity,0;0,0")]
    [InlineData("0,NaN;0,0")]
    [InlineData("0,0;1,Infinity")]
    public void BuildRouteSolveRequest_NonFiniteDelimitedStops_ThrowsParameterException(string stops)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["stops"] = stops,
        };

        var act = () => NAServerParameterTranslation.BuildRouteSolveRequest(parameters);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>();
    }

    [UnitTheory]
    [Operation(Operations.Directions)]
    [InlineData("""{"features":[{"geometry":{"x":1e309,"y":0}},{"geometry":{"x":0,"y":0}}]}""")]
    [InlineData("""{"geometries":[{"x":0,"y":-1e309},{"x":1,"y":1}]}""")]
    [InlineData("""{"points":[[1e309,0],[0,0]]}""")]
    [InlineData("""[[0,1e309],[1,1]]""")]
    public void BuildRouteSolveRequest_OverflowingJsonCoordinates_ThrowsParameterException(string stopsJson)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["stops"] = stopsJson,
        };

        var act = () => NAServerParameterTranslation.BuildRouteSolveRequest(parameters);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*finite*");
    }

    [UnitTheory]
    [Operation(Operations.ClosestFacility)]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("NaN")]
    public void BuildClosestFacilitySolveRequest_NonFiniteCutoff_ThrowsParameterException(string cutoff)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["incidents"] = "0,0",
            ["facilities"] = "1,1",
            ["defaultCutoff"] = cutoff,
        };

        var act = () => NAServerParameterTranslation.BuildClosestFacilitySolveRequest(parameters);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*finite*");
    }

    [UnitTheory]
    [Operation(Operations.OdCostMatrix)]
    [InlineData("Infinity")]
    [InlineData("NaN")]
    public void BuildOdCostMatrixSolveRequest_NonFiniteCutoff_ThrowsParameterException(string cutoff)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["origins"] = "0,0",
            ["destinations"] = "1,1",
            ["defaultCutoff"] = cutoff,
        };

        var act = () => NAServerParameterTranslation.BuildOdCostMatrixSolveRequest(parameters);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*finite*");
    }

    [UnitTest]
    [Operation(Operations.LocationAllocation)]
    public void BuildLocationAllocationSolveRequest_NonFiniteCutoffOrWeight_ThrowsParameterException()
    {
        var badCutoff = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["facilities"] = "0,0",
            ["demandPoints"] = "1,1",
            ["impedanceCutoff"] = "Infinity",
        };
        var cutoffAct = () => NAServerParameterTranslation.BuildLocationAllocationSolveRequest(badCutoff);
        cutoffAct.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*finite*");

        var badWeight = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["facilities"] = "0,0",
            ["demandPoints"] = """{"features":[{"geometry":{"x":1,"y":1},"attributes":{"Weight":1e309}}]}""",
        };
        var weightAct = () => NAServerParameterTranslation.BuildLocationAllocationSolveRequest(badWeight);
        weightAct.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*finite*");
    }
}
