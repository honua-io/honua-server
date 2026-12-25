// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using static Honua.Server.Tests.Features.Protocols.SensorThings.SensorThingsTestData;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

[Collection("Database")]
[Protocol(TestProtocols.SensorThings)]
public sealed class SensorThingsMapRectangleTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = PublicReadHost();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    // A map client sends its view as a polygon with four corners and expects every sensor inside the view.
    [IntegrationTheory]
    [InlineData("-81 25, -80 25, -80 26, -81 26, -81 25", "Miami")]
    [InlineData("-125 24, -66 24, -66 50, -125 50, -125 24", "Miami")]
    [InlineData("-100 -55, 100 -55, 100 55, -100 55, -100 -55", "Miami,Rhine")]
    [InlineData("-125 26, -66 26, -66 50, -125 50, -125 26", "")]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Locations")]
    public async Task GeoIntersects_WithAMapRectangle_ReturnsExactlyTheSensorsInsideIt(string ring, string expected)
    {
        await CreateAsync(_fixture, "Locations", PointLocation("Miami", -80.2, 25.76));
        await CreateAsync(_fixture, "Locations", PointLocation("Rhine", 10, 50));
        var filter = "(location/type eq 'Point' or location/geometry/type eq 'Point') and " +
            $"(geo.intersects(location, geography'Polygon (({ring}))'))";

        var names = await ReadNamesAsync(_fixture, "Locations?$top=200&$count=false&$filter=" + Uri.EscapeDataString(filter));

        names.Should().BeEquivalentTo(expected.Split(',', StringSplitOptions.RemoveEmptyEntries));
    }

    // A map that shows the Pacific sends longitudes beyond the 180th meridian.
    [IntegrationTheory]
    [InlineData("170 -25, 190 -25, 190 -10, 170 -10, 170 -25", "East,West")]
    [InlineData("-190 -25, -170 -25, -170 -10, -190 -10, -190 -25", "East,West")]
    [InlineData("180 -25, 202.5 -25, 202.5 -10, 180 -10, 180 -25", "West")]
    [InlineData("-202.5 -25, -180 -25, -180 -10, -202.5 -10, -202.5 -25", "East")]
    [InlineData("170 -25, 180 -25, 180 -10, 170 -10, 170 -25", "East")]
    [InlineData("-180 -25, -170 -25, -170 -10, -180 -10, -180 -25", "West")]
    [InlineData("-200 -80, 200 -80, 200 80, -200 80, -200 -80", "East,West,Greenwich")]
    [InlineData("170 -25, -170 -25, -170 -10, 170 -10, 170 -25", "Greenwich")]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Locations")]
    public async Task GeoIntersects_WithAViewPastThe180thMeridian_ReturnsTheSensorsOnBothSides(string ring, string expected)
    {
        await CreateAsync(_fixture, "Locations", PointLocation("East", 175, -18));
        await CreateAsync(_fixture, "Locations", PointLocation("West", -175, -18));
        await CreateAsync(_fixture, "Locations", PointLocation("Greenwich", 0, -18));

        var names = await ReadNamesAsync(_fixture, "Locations?$filter=" + Uri.EscapeDataString($"geo.intersects(location, geography'Polygon (({ring}))')"));

        names.Should().BeEquivalentTo(expected.Split(','));
    }

    [IntegrationTheory]
    [InlineData("Point (185 -18)", "West")]
    [InlineData("LineString (170 -18, 190 -18)", "East,West")]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Locations")]
    public async Task GeoIntersects_WithAPointOrLinePastThe180thMeridian_ReturnsTheSensorsOnIt(string shape, string expected)
    {
        await CreateAsync(_fixture, "Locations", PointLocation("East", 175, -18));
        await CreateAsync(_fixture, "Locations", PointLocation("West", -175, -18));

        var names = await ReadNamesAsync(_fixture, "Locations?$filter=" + Uri.EscapeDataString($"geo.intersects(location, geography'{shape}')"));

        names.Should().BeEquivalentTo(expected.Split(','));
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /sta/v1.1/Things")]
    public async Task GeoIntersects_ThroughANavigation_ReadsTheRectangleTheSameWay()
    {
        await CreateAsync(_fixture, "Things", new JsonObject
        {
            ["name"] = "Mobile sensor",
            ["description"] = "Synthetic",
            ["Locations"] = new JsonArray(PointLocation("Miami", -80.2, 25.76))
        });
        var filter = "geo.intersects(Locations/location, geography'Polygon ((-125 24, -66 24, -66 50, -125 50, -125 24))')";

        (await ReadNamesAsync(_fixture, "Things?$filter=" + Uri.EscapeDataString(filter))).Should().Equal("Mobile sensor");
    }
}
