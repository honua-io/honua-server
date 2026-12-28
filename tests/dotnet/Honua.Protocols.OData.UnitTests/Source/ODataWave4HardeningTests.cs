// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.OData.Models;

namespace Honua.Server.Tests.Features.Protocols.OData;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ODataWave4HardeningTests
{
    [Fact]
    public void ODataSpatialGeometry_StringCoordinates_ThrowsJsonException()
    {
        const string payload = """{"type":"Point","coordinates":"[0,0], \"injected\": true"}""";

        var act = () => JsonSerializer.Deserialize<ODataSpatialGeometry>(payload);

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void ODataSpatialGeometry_ArrayCoordinates_DeserializesCleanly()
    {
        const string payload = """{"type":"Point","coordinates":[10,20]}""";

        var geometry = JsonSerializer.Deserialize<ODataSpatialGeometry>(payload);

        geometry.Should().NotBeNull();
        geometry!.Type.Should().Be("Point");
        geometry.CoordinatesJson.Should().Be("[10,20]");
    }
}
