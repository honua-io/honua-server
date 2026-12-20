// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.OData;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ODataGeometryConverterTests
{
    private readonly Honua.Infrastructure.Services.GeometryService _geometryService = new(Options.Create(new LimitsOptions()));

    [Fact]
    public void ConvertGeometryToWkb_WithNorthEastAxisOrder_PreservesCoordinateOrder()
    {
        var geometry = new ODataSpatialGeometry
        {
            Type = "Point",
            CoordinatesJson = "[10, 20]",
            Crs = new ODataSpatialCrs
            {
                Type = "name",
                Properties = new ODataSpatialCrsProperties
                {
                    Name = "EPSG:4269"
                }
            }
        };

        var crsDefinition = new CrsDefinition(
            "http://www.opengis.net/def/crs/EPSG/0/4269",
            4269,
            AxisOrder.NorthEast,
            true);

        var result = ODataGeometryConverter.ConvertGeometryToWkb(
            _geometryService,
            geometry,
            defaultSrid: 4269,
            crsDefinition);

        result.IsSuccess.Should().BeTrue();
        result.Wkb.Should().NotBeNull();

        var parsed = new WKBReader().Read(result.Wkb!);
        parsed.Coordinate.X.Should().Be(10);
        parsed.Coordinate.Y.Should().Be(20);
    }

    [Fact]
    public void ConvertGeometryToWkb_WithTooManyVertices_NamesTheCountAndTheLimit()
    {
        var points = string.Join(",", Enumerable.Range(0, 50_001).Select(index => $"[{index % 180},0]"));
        var geometry = new ODataSpatialGeometry { Type = "MultiPoint", CoordinatesJson = $"[{points}]" };

        var result = ODataGeometryConverter.ConvertGeometryToWkb(
            _geometryService,
            geometry,
            defaultSrid: 4326,
            crsDefinition: null);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Be("Geometry has 50,001 vertices, exceeds maximum allowed (50,000)");
    }

    [UnitTest]
    public void ConvertGeometryToWkb_WithQuotesInGeometryType_EscapesTypeStringInGeoJson()
    {
        string? capturedGeoJson = null;
        var stubService = Substitute.For<IGeometryService>();
        stubService.ConvertGeoJsonToWkb(Arg.Do<string>(json => capturedGeoJson = json), Arg.Any<int>())
            .Returns([]);

        var geometry = new ODataSpatialGeometry
        {
            Type = "Point\",\"coordinates\":[0,0],\"injected\":\"",
            CoordinatesJson = "[1, 2]"
        };

        ODataGeometryConverter.ConvertGeometryToWkb(
            stubService,
            geometry,
            defaultSrid: 4326,
            crsDefinition: null);

        capturedGeoJson.Should().NotBeNull();
        using var document = System.Text.Json.JsonDocument.Parse(capturedGeoJson!);
        document.RootElement.TryGetProperty("injected", out _).Should().BeFalse();
        document.RootElement.GetProperty("type").GetString().Should().Be(geometry.Type);
    }
}
