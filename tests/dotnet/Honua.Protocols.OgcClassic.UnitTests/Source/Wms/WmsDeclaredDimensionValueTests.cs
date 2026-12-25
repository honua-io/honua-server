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
            {"name":"depth","units":"m","nearestValue":true,"multipleValues":true,"default":"10","extent":"10,20,30"},
            {"name":"scenario","units":"","nearestValue":true,"default":"winter","extent":"winter,summer"}]}
        """;

    private const string WithoutDefault =
        """{"dimensions":[{"name":"elevation","units":"CRS:88","nearestValue":true,"extent":"500,490,480"}]}""";

    [UnitTheory]
    [InlineData(Dimensions, "TIME=1900-01-01", "InvalidDimensionValue")]
    [InlineData(Dimensions, "TIME=current", "InvalidDimensionValue")]
    [InlineData(Dimensions, "ELEVATION=high", "InvalidDimensionValue")]
    [InlineData(Dimensions, "ELEVATION=490,480", "InvalidDimensionValue")]
    [InlineData(Dimensions, "DIM_SCENARIO=summer", "InvalidDimensionValue")]
    [InlineData(WithoutDefault, "ELEVATION=490", "InvalidDimensionValue")]
    [InlineData(WithoutDefault, "", "MissingDimensionValue")]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task ValueWithoutAMap_IsRefused(string declared, string requested, string code)
    {
        foreach (var request in new[] { "GetMap", "GetFeatureInfo" })
        {
            var (response, body) = await ExecuteAsync(declared, request, requested);

            response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
            Encoding.UTF8.GetString(body).Should().Contain($"code=\"{code}\"");
        }
    }

    [UnitTheory]
    [InlineData("ELEVATION=490", "ELEVATION=500 CRS:88")]
    [InlineData("DIM_DEPTH=20,30", "DIM_DEPTH=10 m")]
    [InlineData("DIM_DEPTH=20/30", "DIM_DEPTH=10 m")]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task NearestValueDimension_AnswersWithTheDefaultAndNamesIt(string requested, string used)
    {
        foreach (var request in new[] { "GetMap", "GetFeatureInfo" })
        {
            var (response, body) = await ExecuteAsync(Dimensions, request, requested);

            response.StatusCode.Should().Be(StatusCodes.Status200OK, Encoding.UTF8.GetString(body));
            response.Headers["Warning"].Should().ContainSingle(static warning => warning!.Contains("Nearest"))
                .Which.Should().Be($"99 Nearest value used: {used}");
        }
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task OmittedDimensions_AnswerWithTheDefaultsAndNameThem()
    {
        var (response, body) = await ExecuteAsync(Dimensions, "GetMap", "");

        response.StatusCode.Should().Be(StatusCodes.Status200OK, Encoding.UTF8.GetString(body));
        response.Headers["Warning"].Should().Equal(
            "99 Default value used: TIME=2000-01-01T00:00:30Z ISO8601",
            "99 Default value used: ELEVATION=500 CRS:88",
            "99 Default value used: DIM_DEPTH=10 m",
            "99 Default value used: DIM_SCENARIO=winter");
    }

    [UnitTheory]
    [InlineData("TIME=2000-01-01T00:00:30.000Z&ELEVATION=500.0")]
    [InlineData("DIM_UNDECLARED=7")]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task DefaultOrUndeclaredDimension_DrawsTheMap(string requested)
    {
        var (response, body) = await ExecuteAsync(Dimensions, "GetMap", requested);

        response.StatusCode.Should().Be(StatusCodes.Status200OK, Encoding.UTF8.GetString(body));
        response.ContentType.Should().Be("image/png");
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_BoxSeveralWorldsWide_DrawsTheWorldInTheMiddle()
    {
        var (response, body) = await ExecuteAsync(Dimensions, "GetMap", "CRS=EPSG:3857&BBOX=-60000000,-60000000,60000000,60000000");

        response.StatusCode.Should().Be(StatusCodes.Status200OK, Encoding.UTF8.GetString(body));
        using var map = SKBitmap.Decode(body);
        map.GetPixel(32, 32).Alpha.Should().BePositive("the feature is at the centre of the world");
        map.GetPixel(2, 2).Alpha.Should().Be(0, "that corner is outside the world");
    }

    private static async Task<(HttpResponse Response, byte[] Body)> ExecuteAsync(
        string declared, string request, string requested)
    {
        var box = requested.Contains("BBOX=", StringComparison.Ordinal) ? "" : "&CRS=CRS:84&BBOX=-1,-1,1,1";
        var resource = WmsCqlAndHtmlTests.CreateResource();
        resource = resource with
        {
            Extensions = new Dictionary<string, JsonElement> { ["wms"] = JsonElement.Parse(declared).Clone() }
        };
        await using var services = WmsCqlAndHtmlTests.BuildWmsServices(
            resource, WmsCqlAndHtmlTests.CreateSampleFeatureReader(), Substitute.For<ISqlFilterTranslator>());
        return await WmsCqlAndHtmlTests.ExecuteWmsResponseAsync(
            services,
            $"?SERVICE=WMS&VERSION=1.3.0&REQUEST={request}&LAYERS=test-service:parcels&QUERY_LAYERS=test-service:parcels&STYLES="
            + $"{box}&WIDTH=64&HEIGHT=64&FORMAT=image/png&TRANSPARENT=TRUE&I=32&J=32&INFO_FORMAT=application/json&{requested}");
    }
}
