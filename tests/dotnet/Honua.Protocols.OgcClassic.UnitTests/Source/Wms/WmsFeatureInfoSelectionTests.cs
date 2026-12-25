// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;
using static Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms.WmsSharedDatasetFeatureInfoTests;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Protocol(TestProtocols.Wms13, TestProtocols.Wms111)]
[Operation(Operations.Wms)]
public sealed class WmsFeatureInfoSelectionTests
{
    // The map is 64 pixels wide over 2 degrees; the click is the centre of pixel (32, 32).
    private const double PixelSize = 2.0 / 64;
    private const double ClickX = PixelSize / 2;
    private const double ClickY = -PixelSize / 2;

    [UnitTheory]
    [InlineData(OpenLayer, ClosedLayer, "")]
    [InlineData(ClosedLayer, OpenLayer, "")]
    [InlineData(OpenLayer, ClosedLayer, "&FEATURE_COUNT=1")]
    [InlineData(OpenLayer, ClosedLayer, "&FEATURE_COUNT=2")]
    [InlineData(ClosedLayer, OpenLayer, "&FEATURE_COUNT=2")]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms130_FeatureCount_AppliesToEachLayer(string first, string second, string featureCount)
    {
        var each = featureCount.EndsWith('2') ? 2 : 1;

        var layers = await IdentifyAsync(Query("1.3.0", $"{first},{second}", featureCount), PointsAtClick(5), "layer");

        layers.Should().Equal([.. Enumerable.Repeat(first, each), .. Enumerable.Repeat(second, each)]);
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms111, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms111_FeatureCount_AppliesToTheWholeResponse()
        => (await IdentifyAsync(Query("1.1.1", $"{OpenLayer},{ClosedLayer}", "&FEATURE_COUNT=2"), PointsAtClick(5), "layer"))
            .Should().Equal(OpenLayer, OpenLayer);

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms130_FeatureCountAboveTheResponseLimit_SharesTheLimitBetweenLayers()
    {
        var layers = await IdentifyAsync(Query("1.3.0", $"{OpenLayer},{ClosedLayer}", "&FEATURE_COUNT=100000"), PointsAtClick(1500), "layer");

        layers.Should().HaveCount(1000);
        layers.Count(static layer => layer == OpenLayer).Should().Be(500);
    }

    [UnitTheory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("many")]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms130_FeatureCountThatIsNotAPositiveInteger_MeansOne(string featureCount)
        => (await IdentifyAsync(Query("1.3.0", OpenLayer, $"&FEATURE_COUNT={featureCount}"), PointsAtClick(5), "layer"))
            .Should().ContainSingle();

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms111, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms111_FeatureCountThatIsNotAPositiveInteger_IsRefused()
    {
        await using var services = CreateServices(PointsAtClick(1));

        var (_, _, body) = await WmsCqlAndHtmlTests.ExecuteWmsAsync(services, Query("1.1.1", OpenLayer, "&FEATURE_COUNT=0"));

        Encoding.UTF8.GetString(body).Should().Contain("FEATURE_COUNT must be a positive integer.");
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetFeatureInfo_NeighbourWithLowerKeyWithinTolerance_ReturnsTheNearestFeatureFirst()
    {
        Geometry[] rows =
        [
            BoxAround(ClickX - (3 * PixelSize), PixelSize),
            new Point(ClickX + (2 * PixelSize), ClickY),
            BoxAround(ClickX, PixelSize),
        ];

        (await IdentifyAsync(Query("1.3.0", OpenLayer, ""), rows, "row")).Should().Equal("2");
        (await IdentifyAsync(Query("1.3.0", OpenLayer, "&FEATURE_COUNT=3"), rows, "row")).Should().HaveCount(3).And.StartWith("2");
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetFeatureInfo_ManyNeighboursWithinTolerance_StillReturnsTheFeatureUnderThePixel()
    {
        Geometry[] rows =
        [
            .. Enumerable.Repeat(new Point(ClickX + (2 * PixelSize), ClickY), 500),
            new Point(ClickX, ClickY),
        ];

        (await IdentifyAsync(Query("1.3.0", OpenLayer, ""), rows, "row")).Should().Equal("500");
    }

    [UnitTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetFeatureInfo_ManyFeaturesWithoutDistinctIds_ReturnsAsManyAsAsked()
    {
        await using var services = CreateServices(PointsAtClick(150), static _ => 0);

        var (_, _, body) = await WmsCqlAndHtmlTests.ExecuteWmsAsync(services, Query("1.3.0", OpenLayer, "&FEATURE_COUNT=5"));

        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(5);
    }

    private static async Task<string?[]> IdentifyAsync(string query, Geometry[] rows, string member)
    {
        await using var services = CreateServices(rows);
        var (status, _, body) = await WmsCqlAndHtmlTests.ExecuteWmsAsync(services, query);
        status.Should().Be(StatusCodes.Status200OK, Encoding.UTF8.GetString(body));
        using var document = JsonDocument.Parse(body);
        return [.. document.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => member == "row"
                ? feature.GetProperty("attributes").GetProperty("name").GetString()
                : feature.GetProperty("layer").GetString())];
    }

    private static string Query(string version, string layers, string featureCount)
        => $"?SERVICE=WMS&VERSION={version}&REQUEST=GetFeatureInfo&LAYERS={layers}&QUERY_LAYERS={layers}&STYLES="
           + (version == "1.3.0" ? "&CRS=CRS:84&I=32&J=32" : "&SRS=EPSG:4326&X=32&Y=32")
           + $"&BBOX=-1,-1,1,1&WIDTH=64&HEIGHT=64&INFO_FORMAT=application/json{featureCount}";

    private static Geometry[] PointsAtClick(int count) => [.. Enumerable.Repeat(new Point(ClickX, ClickY), count)];

    private static Geometry BoxAround(double centreX, double halfWidth)
        => new GeometryFactory().ToGeometry(new Envelope(centreX - halfWidth, centreX + halfWidth, ClickY - halfWidth, ClickY + halfWidth));

    // Answers in key order, as a source table does when the query names no order.
    private static ServiceProvider CreateServices(Geometry[] rows, Func<int, long>? idOfRow = null)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var query = call.Arg<FeatureQuery>();
                var box = new WKBReader().Read(query.SpatialFilter!.Value.Geometry);
                var items = rows
                    .Select((geometry, index) => (geometry, index))
                    .Where(row => row.geometry.Intersects(box))
                    .Take(query.Limit ?? int.MaxValue)
                    .Select(row => new Feature
                    {
                        Id = idOfRow?.Invoke(row.index) ?? row.index,
                        Geometry = new WKBWriter().Write(row.geometry),
                        Attributes = ImmutableDictionary<string, object?>.Empty.Add("name", $"{row.index}")
                    })
                    .ToImmutableArray();
                return Task.FromResult(new QueryResult<Feature> { Items = items, TotalCount = items.Length });
            });
        return WmsCqlAndHtmlTests.BuildWmsServices(CreateTwoLayerService(), reader, Substitute.For<ISqlFilterTranslator>());
    }
}
