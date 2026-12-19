// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Geoprocessing;
using Honua.Protocols.GeoServices.GPServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Protocols.GeoServices.UnitTests.GPServer;

// submitJob maps only GeoprocessingValidationException (and other domain exceptions) to 400;
// malformed routing inputs that raised JsonException or InvalidOperationException fell through
// to the catch-all 500. Every malformed client value must surface as a validation error.
[Protocol(TestProtocols.GPServer)]
public sealed class RoutingAsyncWebToolsMalformedInputTests
{
    [UnitTheory]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    [InlineData("Incidents", "{not json")]
    [InlineData("Incidents", """{"features":[1]}""")]
    [InlineData("Incidents", """{"features":[{"geometry":"x"}]}""")]
    [InlineData("Facilities", """{"features":[[{"geometry":{"x":0,"y":0}}]]}""")]
    [InlineData("outSR", "{not json")]
    [InlineData("inSR", "{\"wkid\":")]
    public void Translate_MalformedClientValue_ThrowsValidationException(string name, string value)
    {
        var definition = RoutingProcessDefinitions.Create()
            .Single(candidate => candidate.ProcessId == RoutingProcessDefinitions.ClosestFacilities);
        var raw = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [name] = value,
        };

        var act = () => RoutingAsyncWebTools.Translate(definition, raw, environmentOutSr: null);

        act.Should().Throw<GeoprocessingValidationException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void Translate_FeatureWithoutGeometry_IsAccepted()
    {
        var definition = RoutingProcessDefinitions.Create()
            .Single(candidate => candidate.ProcessId == RoutingProcessDefinitions.ClosestFacilities);
        var raw = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Incidents"] = """{"features":[{"attributes":{"Name":"a"}},{"geometry":null}]}""",
        };

        var translated = RoutingAsyncWebTools.Translate(definition, raw, environmentOutSr: null);

        translated.Should().ContainKey("incidents");
    }
}
