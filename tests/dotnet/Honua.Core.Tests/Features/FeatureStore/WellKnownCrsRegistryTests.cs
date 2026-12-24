// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.Shared.Models;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed class WellKnownCrsRegistryTests
{
    [UnitTheory]
    [InlineData("EPSG:4326", 4326, AxisOrder.NorthEast)]
    [InlineData("CRS:84", 4326, AxisOrder.EastNorth)]
    [InlineData("SRID=3857", 3857, AxisOrder.EastNorth)]
    [InlineData("EPSG:http://www.opengis.net/def/crs/EPSG/0/4326", 4326, AxisOrder.NorthEast)]
    [InlineData("EPSG:http://www.opengis.net/def/crs/EPSG/0/3857", 3857, AxisOrder.EastNorth)]
    [InlineData("EPSG:http://www.opengis.net/def/crs/OGC/1.3/CRS84", 4326, AxisOrder.EastNorth)]
    [InlineData("urn:ogc:def:crs:EPSG::http://www.opengis.net/def/crs/EPSG/0/3857", 3857, AxisOrder.EastNorth)]
    public async Task ResolveAsync_ReadsEachSpelling(string identifier, int srid, AxisOrder axisOrder)
    {
        var definition = await new WellKnownCrsRegistry().ResolveAsync(identifier);

        definition.Should().NotBeNull();
        (definition!.Value.Srid, definition.Value.AxisOrder).Should().Be((srid, axisOrder));
    }

    [UnitTheory]
    [InlineData("local")]
    [InlineData("EPSG:local")]
    [InlineData("EPSG:99999999999")]
    public async Task ResolveAsync_RefusesTextThatNamesNoCode(string identifier)
        => (await new WellKnownCrsRegistry().ResolveAsync(identifier)).Should().BeNull();
}
