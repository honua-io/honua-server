// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.GeoServices.NAServer;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.NAServer;

[Protocol(TestProtocols.NAServer)]
public sealed class NAServerInputFidelityTests
{
    private const string TwoStops = "-157.85,21.30;-157.86,21.31";

    [UnitTest]
    [Operation(Operations.OdCostMatrix)]
    public void BuildOdCostMatrixSolveRequest_DestinationWithoutGeometry_RejectsNamingTheEntry()
    {
        var parameters = Parameters(
            ("origins", "-157.85,21.30"),
            ("destinations", """
                {"features":[
                  {"geometry":{"x":-157.85,"y":21.30}},
                  {"geometry":null},
                  {"geometry":{"x":-157.86,"y":21.31}}
                ]}
                """));

        var act = () => NAServerParameterTranslation.BuildOdCostMatrixSolveRequest(parameters);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*'destinations' entry 1*");
    }

    [UnitTheory]
    [Operation(Operations.Directions)]
    [InlineData("""{"geometries":[{"x":-157.85,"y":21.30},{"x":"a","y":21.31},{"x":-157.86,"y":21.31}]}""")]
    [InlineData("""{"points":[[-157.85,21.30],[-157.86],[-157.86,21.31]]}""")]
    [InlineData("""[[-157.85,21.30],"-157.86,21.31",[-157.86,21.31]]""")]
    public void ParsePoints_EntryWithoutUsableCoordinates_RejectsNamingTheEntry(string stops)
    {
        var act = () => NAServerParameterTranslation.ParsePoints(stops, "stops");

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*'stops' entry 1*");
    }

    [UnitTest]
    [Operation(Operations.LocationAllocation)]
    public void ParseDemandPoints_FeatureWithoutGeometry_RejectsNamingTheEntry()
    {
        const string demand = """
            {"features":[
              {"geometry":{"x":-157.85,"y":21.30},"attributes":{"Weight":2}},
              {"attributes":{"Weight":3}}
            ]}
            """;

        var act = () => NAServerParameterTranslation.ParseDemandPoints(demand);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*'demandPoints' entry 1*");
    }

    [UnitTest]
    [Operation(Operations.Directions)]
    public void BuildRouteSolveRequest_BarrierFeatureWithoutGeometry_Rejects()
    {
        var parameters = Parameters(
            ("stops", TwoStops),
            ("barriers", """{"features":[{"attributes":{"Name":"closure"}}]}"""));

        var act = () => NAServerParameterTranslation.BuildRouteSolveRequest(parameters);

        act.Should().Throw<NAServerParameterTranslation.NAServerParameterException>()
            .WithMessage("*'barriers' feature 0 has no geometry*");
    }

    private static Dictionary<string, string> Parameters(params (string Key, string Value)[] entries)
        => entries.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
}
