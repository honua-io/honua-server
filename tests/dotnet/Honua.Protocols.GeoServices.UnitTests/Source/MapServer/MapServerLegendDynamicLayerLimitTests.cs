// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Protocols.GeoServices.MapServer;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

public sealed class MapServerLegendDynamicLayerLimitTests
{
    [UnitTheory]
    [InlineData("""{"renderer":{"type":5,"uniqueValueInfos":[]}}""")]
    [InlineData("""{"renderer":{"type":{"name":"uniqueValue"}}}""")]
    [InlineData("""{"renderer":{"type":["classBreaks"]}}""")]
    [InlineData("""{"renderer":{"type":true}}""")]
    public void TryValidateDynamicLayerLegendLimits_NonStringRendererType_DoesNotThrow(string drawingInfoJson)
    {
        string? error = null;

        var validate = () => MapServerEndpoints.TryValidateDynamicLayerLegendLimits([drawingInfoJson], out error);

        validate.Should().NotThrow().Which.Should().BeTrue();
        error.Should().BeNull();
    }

    [UnitTest]
    public void TryValidateDynamicLayerLegendLimits_OversizedUniqueValueRenderer_IsRefused()
    {
        var infos = string.Join(',', Enumerable.Range(0, MapServerEndpoints.MaxLegendEntriesPerLayer + 1)
            .Select(static value => "{\"value\":\"" + value.ToString(CultureInfo.InvariantCulture) + "\",\"symbol\":{}}"));
        var drawingInfoJson = "{\"renderer\":{\"type\":\"uniqueValue\",\"uniqueValueInfos\":[" + infos + "]}}";

        var valid = MapServerEndpoints.TryValidateDynamicLayerLegendLimits([drawingInfoJson], out var error);

        valid.Should().BeFalse();
        error.Should().Contain("legend entries");
    }
}
