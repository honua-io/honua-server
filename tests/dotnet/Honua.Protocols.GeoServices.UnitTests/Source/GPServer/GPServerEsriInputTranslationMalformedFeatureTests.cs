// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.GeoServices.GPServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Protocols.GeoServices.UnitTests.GPServer;

// A single-feature FeatureSet whose feature is not a JSON object made TryGetProperty throw
// InvalidOperationException, which submitJob/execute mapped to a 500. It must come back as a
// translation capability message (400) like the other malformed FeatureSet shapes.
[Protocol(TestProtocols.GPServer)]
public sealed class GPServerEsriInputTranslationMalformedFeatureTests
{
    [UnitTheory]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    [InlineData("""{"features":[1]}""")]
    [InlineData("""{"features":["geometry"]}""")]
    [InlineData("""{"features":[[{"geometry":{"x":0,"y":0}}]]}""")]
    [InlineData("""{"features":[null]}""")]
    public void Translate_SingleNonObjectFeature_ReturnsCapabilityMessage(string featureSet)
    {
        var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Input_Geometry"] = featureSet,
        };

        var result = GPServerEsriInputTranslation.Translate(inputs);

        result.CapabilityMessage.Should().Contain("Input_Geometry");
        result.Translated.Should().BeFalse();
    }
}
