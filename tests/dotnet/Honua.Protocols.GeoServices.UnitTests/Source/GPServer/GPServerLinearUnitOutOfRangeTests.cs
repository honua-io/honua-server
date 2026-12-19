// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Geoprocessing;
using Honua.Protocols.GeoServices.GPServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Protocols.GeoServices.UnitTests.GPServer;

// A linear/areal unit distance such as 1e400 overflows double to Infinity in System.Text.Json.
// Passing "Infinity <units>" downstream lets invalid numeric input bypass parameter translation
// instead of failing at the GP validation boundary (400).
[Protocol(TestProtocols.GPServer)]
public sealed class GPServerLinearUnitOutOfRangeTests
{
    [UnitTheory]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    [InlineData("""{"distance":1e400,"units":"esriMeters"}""")]
    [InlineData("""{"distance":-1e400,"units":"esriSquareKilometers"}""")]
    public void TranslateInbound_UnitDistanceBeyondDoubleRange_ThrowsValidationException(string value)
    {
        var input = new Dictionary<string, string>
        {
            ["Buffer_Distance"] = value,
        };

        var act = () => GPServerParameterTranslation.TranslateInbound(input);

        act.Should().Throw<GeoprocessingValidationException>()
            .WithMessage("*distance*finite*");
    }
}
