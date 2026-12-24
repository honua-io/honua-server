// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Protocol(TestProtocols.Wms13)]
[Operation(Operations.Wms)]
public sealed class WmsDeclaredDimensionValueTests
{
    private const string Dimensions =
        """
        {"dimensions":[
            {"name":"time","units":"ISO8601","default":"2000-01-01T00:00:30Z","extent":"2000-01-01T00:00:00Z/2000-01-01T00:01:00Z/PT5S"},
            {"name":"elevation","units":"CRS:88","nearestValue":true,"default":"500","extent":"500,490,480"},
            {"name":"scenario","units":"","extent":"winter,summer"}]}
        """;

    [UnitTheory]
    [InlineData("TIME=1900-01-01")]
    [InlineData("ELEVATION=490")]
    [InlineData("DIM_SCENARIO=summer")]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task ValueOtherThanTheDeclaredDefault_IsRefused(string dimension)
    {
        foreach (var request in new[] { "GetMap", "GetFeatureInfo" })
        {
            var (status, _, body) = await ExecuteAsync(request, dimension);

            status.Should().Be(StatusCodes.Status400BadRequest);
            Encoding.UTF8.GetString(body).Should().Contain("code=\"InvalidDimensionValue\"");
        }
    }

    [UnitTheory]
    [InlineData("")]
    [InlineData("TIME=2000-01-01T00:00:30.000Z&ELEVATION=500.0")]
    [InlineData("DIM_UNDECLARED=7")]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task DefaultOrUndeclaredDimension_DrawsTheMap(string dimensions)
    {
        var (status, contentType, body) = await ExecuteAsync("GetMap", dimensions);

        status.Should().Be(StatusCodes.Status200OK, Encoding.UTF8.GetString(body));
        contentType.Should().Be("image/png");
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_BoxSeveralWorldsWide_DrawsTheWorldInTheMiddle()
    {
        var (status, _, body) = await ExecuteAsync("GetMap", "", "&CRS=EPSG:3857&BBOX=-60000000,-60000000,60000000,60000000");

        status.Should().Be(StatusCodes.Status200OK, Encoding.UTF8.GetString(body));
        using var map = SKBitmap.Decode(body);
        map.GetPixel(32, 32).Alpha.Should().BePositive("the feature is at the centre of the world");
        map.GetPixel(2, 2).Alpha.Should().Be(0, "that corner is outside the world");
    }

    private static async Task<(int Status, string ContentType, byte[] Body)> ExecuteAsync(
        string request, string dimensions, string box = "&CRS=CRS:84&BBOX=-1,-1,1,1")
    {
        var resource = WmsCqlAndHtmlTests.CreateResource();
        resource = resource with
        {
            Extensions = new Dictionary<string, JsonElement> { ["wms"] = JsonElement.Parse(Dimensions).Clone() }
        };
        await using var services = WmsCqlAndHtmlTests.BuildWmsServices(
            resource, WmsCqlAndHtmlTests.CreateSampleFeatureReader(), Substitute.For<ISqlFilterTranslator>());
        return await WmsCqlAndHtmlTests.ExecuteWmsAsync(
            services,
            $"?SERVICE=WMS&VERSION=1.3.0&REQUEST={request}&LAYERS=test-service:parcels&QUERY_LAYERS=test-service:parcels&STYLES="
            + $"{box}&WIDTH=64&HEIGHT=64&FORMAT=image/png&TRANSPARENT=TRUE&I=32&J=32&INFO_FORMAT=application/json&{dimensions}");
    }
}
