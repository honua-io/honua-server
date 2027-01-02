// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

public partial class ImageServerEndpointsTests
{
    private const string WorldEnvelope =
        """{"xmin":-180,"ymin":-90,"xmax":180,"ymax":90,"spatialReference":{"wkid":4326}}""";
    private const string WaterClass =
        """{"classes":[{"id":1,"name":"water","geometry":{"rings":[[[-1,-1],[-1,1],[1,1],[1,-1],[-1,-1]]]}}]}""";
    private const string OriginPoint =
        """{"geometries":[{"x":0,"y":0,"spatialReference":{"wkid":4326}}],"geometryType":"esriGeometryPoint"}""";
    private const string ThreeStopColormap =
        """{"rasterFunction":"Colormap","rasterFunctionArguments":{"Colormap":[[0,0,0,0],[128,255,0,0],[255,255,255,255]]}}""";
    private static readonly byte[] SelectedRasterImage = [0x89, 0x50, 0x4E, 0x47];
    private static readonly int[][] ThreeStops = [[0, 0, 0, 0], [128, 255, 0, 0], [255, 255, 255, 255]];

    private static readonly string[] RouteBases =
    [
        $"/rest/services/{TestLayerId}/ImageServer",
        $"/rest/services/{WebAppFixture.TestServiceId}/ImageServer",
    ];

    private sealed record RouteAnswer(Action<JsonElement> Verify, params (string Name, string Value)[] Parameters);

    private static readonly Dictionary<string, RouteAnswer> StoredRasterAnswers = new()
    {
        ["statistics"] = new(answer => VerifyStatistics(answer.GetProperty("statistics"))),
        ["histograms"] = new(answer => VerifyHistogram(answer.GetProperty("histograms"))),
        ["computeHistograms"] = new(
            answer => VerifyHistogram(answer.GetProperty("histograms")),
            ("geometryType", "esriGeometryEnvelope"), ("geometry", WorldEnvelope)),
        ["computeStatisticsHistograms"] = new(
            answer =>
            {
                VerifyStatistics(answer.GetProperty("statistics"));
                VerifyHistogram(answer.GetProperty("histograms"));
            },
            ("geometryType", "esriGeometryEnvelope"), ("geometry", WorldEnvelope)),
        ["computeClassStatistics"] = new(VerifyWaterSignature, ("classDescriptions", WaterClass)),
        ["computePixelLocation"] = new(
            answer =>
            {
                var pixel = answer.GetProperty("geometries")[0];
                pixel.GetProperty("x").GetDouble().Should().BeApproximately(180 / 1.40625, 0.0001);
                pixel.GetProperty("y").GetDouble().Should().BeApproximately(90 / 0.703125, 0.0001);
            },
            ("geometries", OriginPoint)),
        ["computeCacheInfo"] = new(answer => VerifyWorldExtent(answer.GetProperty("cacheInfo").GetProperty("extent"))),
        ["queryBoundary"] = new(VerifyWorldBoundary),
        ["query"] = new(
            answer =>
            {
                var feature = answer.GetProperty("features").EnumerateArray().Should().ContainSingle().Subject;
                feature.GetProperty("attributes").GetProperty("OBJECTID").GetInt64().Should().Be(100);
                feature.TryGetProperty("geometry", out _).Should().BeFalse();
            },
            ("where", "1=1"), ("returnGeometry", "false")),
        ["keyProperties"] = new(
            answer =>
            {
                answer.GetProperty("BandCount").GetInt32().Should().Be(1);
                answer.GetProperty("MaxCellSize").GetDouble().Should().BeApproximately(1.40625, 1e-6);
                answer.GetProperty("LowCellSize").GetDouble().Should().BeApproximately(0.703125, 1e-6);
                answer.GetProperty("BandProperties").EnumerateArray()
                    .Select(static band => band.GetProperty("BandName").GetString()).Should().Equal("Band_1");
            }),
        ["legend"] = new(
            answer =>
            {
                var legend = answer.GetProperty("layers")[0].GetProperty("legend");
                legend.GetArrayLength().Should().Be(3);
                legend[0].GetProperty("label").GetString().Should().Be("0");
            },
            ("renderingRule", ThreeStopColormap)),
        ["colormap"] = new(
            answer => answer.GetProperty("colormap").EnumerateArray()
                .Select(static stop => stop.EnumerateArray().Select(static part => part.GetInt32()).ToArray())
                .Should().BeEquivalentTo(ThreeStops, static options => options.WithStrictOrdering()),
            ("renderingRule", ThreeStopColormap)),
        ["rasterFunctionInfos"] = new(
            answer => NamesOf(answer.GetProperty("rasterFunctionInfos")).Should().Equal(
                "None", "Identity", "Stretch", "Colormap", "Clip", "ExtractBand", "BandArithmetic",
                "Hillshade", "Slope", "Aspect")),
        ["rasterAttributeTable"] = new(
            answer =>
            {
                answer.GetProperty("objectIdFieldName").GetString().Should().Be("OBJECTID");
                NamesOf(answer.GetProperty("fields")).Should().Equal("OBJECTID", "Value", "Count");
                answer.GetProperty("features").GetArrayLength().Should().Be(0);
            }),
    };

    private static readonly Dictionary<string, RouteAnswer> StoredDescriptionAnswers = new()
    {
        ["conf.json"] = new(answer =>
        {
            VerifyWorldExtent(answer.GetProperty("extent"));
            answer.GetProperty("bandCount").GetInt32().Should().Be(1);
            answer.GetProperty("pixelType").GetString().Should().Be("U8");
        }),
        ["100/info"] = new(answer =>
        {
            answer.GetProperty("blockWidth").GetInt32().Should().Be(256);
            answer.GetProperty("bandCount").GetInt32().Should().Be(1);
            answer.GetProperty("pixelType").GetString().Should().Be("U8");
            VerifyWorldExtent(answer.GetProperty("extent"));
        }),
        ["100/info/keyProperties"] = new(answer =>
        {
            answer.GetProperty("BandCount").GetInt32().Should().Be(1);
            answer.GetProperty("DataType").GetString().Should().Be("U8");
        }),
        ["100/info/histograms"] = new(answer => VerifyHistogram(answer.GetProperty("histograms"))),
    };

    private static readonly Dictionary<string, RouteAnswer> SampledPixelAnswers = new()
    {
        ["getSamples"] = new(
            answer =>
            {
                var sample = answer.GetProperty("samples").EnumerateArray().Should().ContainSingle().Subject;
                sample.GetProperty("value").GetString().Should().Be("42");
                VerifyLocation(sample.GetProperty("location"), 3.5, 1);
            },
            ("geometryType", "esriGeometryPoint"),
            ("geometry", """{"x":3.5,"y":1,"spatialReference":{"wkid":4326}}""")),
        ["identify"] = new(
            answer =>
            {
                answer.GetProperty("value").GetString().Should().Be("42");
                answer.GetProperty("properties").GetProperty("Band_1").GetDouble().Should().Be(42);
                VerifyLocation(answer.GetProperty("location"), 3.5, 1);
            },
            ("geometryType", "esriGeometryPoint"), ("geometry", "3.5,1"), ("sr", "4326")),
    };

    [IntegrationTheory]
    [InlineData("statistics")]
    [InlineData("histograms")]
    [InlineData("computeHistograms")]
    [InlineData("computeStatisticsHistograms")]
    [InlineData("computeClassStatistics")]
    [InlineData("computePixelLocation")]
    [InlineData("computeCacheInfo")]
    [InlineData("queryBoundary")]
    [InlineData("query")]
    [InlineData("keyProperties")]
    [InlineData("legend")]
    [InlineData("colormap")]
    [InlineData("rasterFunctionInfos")]
    [InlineData("rasterAttributeTable")]
    [Operation(Operations.Query, Operations.Metadata)]
    [Endpoint("GET /rest/services/{id}/ImageServer/queryBoundary")]
    [Endpoint("POST /rest/services/{id}/ImageServer/computeClassStatistics")]
    [Endpoint("POST /rest/services/{id}/ImageServer/computeHistograms")]
    [Endpoint("POST /rest/services/{id}/ImageServer/histograms")]
    [Endpoint("POST /rest/services/{id}/ImageServer/query")]
    [Endpoint("POST /rest/services/{id}/ImageServer/queryBoundary")]
    [Endpoint("POST /rest/services/{id}/ImageServer/rasterAttributeTable")]
    [Endpoint("POST /rest/services/{id}/ImageServer/rasterFunctionInfos")]
    [Endpoint("POST /rest/services/{id}/ImageServer/statistics")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/colormap")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/colormap")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/computeCacheInfo")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/computeCacheInfo")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/computeClassStatistics")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/computeClassStatistics")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/computeHistograms")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/computeHistograms")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/computePixelLocation")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/computePixelLocation")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/computeStatisticsHistograms")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/histograms")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/histograms")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/keyProperties")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/keyProperties")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/legend")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/query")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/query")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/queryBoundary")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/queryBoundary")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/rasterAttributeTable")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/rasterAttributeTable")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/rasterFunctionInfos")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/rasterFunctionInfos")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/statistics")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/statistics")]
    public async Task RasterOperation_ByLayerAndServiceGetAndPost_DescribesTheStoredRaster(string operation)
        => await VerifyGetAndPostAsync(_defaultHost.Application.Client, operation, StoredRasterAnswers[operation]);

    [IntegrationTheory]
    [InlineData("getSamples")]
    [InlineData("identify")]
    [Operation(Operations.Query, Operations.Identify)]
    [Endpoint("POST /rest/services/{id}/ImageServer/getSamples")]
    [Endpoint("POST /rest/services/{id}/ImageServer/identify")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/getSamples")]
    [Endpoint("POST /rest/services/{serviceId}/ImageServer/identify")]
    public async Task PixelRead_ByLayerAndServiceGetAndPost_ReturnsTheValueAtTheRequestedPoint(string operation)
    {
        await using var host = await UseRasterStoreAsync(CreateSamplingRasterStoreSubstitute());
        await VerifyGetAndPostAsync(host.Client, operation, SampledPixelAnswers[operation]);
    }

    [IntegrationTheory]
    [InlineData("conf.json")]
    [InlineData("100/info")]
    [InlineData("100/info/keyProperties")]
    [InlineData("100/info/histograms")]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /rest/services/{id}/ImageServer/conf.json")]
    [Endpoint("GET /rest/services/{id}/ImageServer/{rasterId}/info/keyProperties")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/{rasterId}/info")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/{rasterId}/info/histograms")]
    public async Task RasterDescription_ByLayerAndService_DescribesTheStoredRaster(string resource)
    {
        foreach (var routeBase in RouteBases)
        {
            await VerifyGetAsync(_defaultHost.Application.Client, $"{routeBase}/{resource}", StoredDescriptionAnswers[resource]);
        }
    }

    [IntegrationTheory]
    [InlineData("200/image?format=png&f=image")]
    [InlineData("200/thumbnail")]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/{rasterId}/image")]
    [Endpoint("GET /rest/services/{serviceId}/ImageServer/{rasterId}/thumbnail")]
    public async Task RasterItemPicture_ByService_DrawsOnlyTheRequestedRaster(string resource)
    {
        var store = CreateMultiRasterStoreSubstitute();
        var drawnRasters = new List<(int Layer, long Raster)>();
        store.ExportImageAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                drawnRasters.Add((call.ArgAt<int>(0), call.ArgAt<long>(1)));
                return new RasterResult
                {
                    Data = SelectedRasterImage,
                    ContentType = "image/png",
                    Width = 256,
                    Height = 256,
                    Srid = 4326,
                };
            });
        await using var host = await UseRasterStoreAsync(store);

        var image = await host.Client.GetByteArrayAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/ImageServer/{resource}");

        image.Should().Equal(SelectedRasterImage);
        drawnRasters.Should().Equal((TestLayerId, 200));
    }

    private static async Task VerifyGetAndPostAsync(HttpClient client, string operation, RouteAnswer expected)
    {
        foreach (var path in RouteBases.Select(routeBase => $"{routeBase}/{operation}"))
        {
            await VerifyGetAsync(client, path, expected);

            using var form = new FormUrlEncodedContent(
                expected.Parameters.Select(static parameter => KeyValuePair.Create(parameter.Name, parameter.Value))
                    .Append(KeyValuePair.Create("f", "json")));
            using var response = await client.PostAsync(path, form);
            await VerifyAnswerAsync($"POST {path}", response, expected);
        }
    }

    private static async Task VerifyGetAsync(HttpClient client, string path, RouteAnswer expected)
    {
        var query = string.Concat(expected.Parameters.Select(static parameter =>
            $"&{parameter.Name}={Uri.EscapeDataString(parameter.Value)}"));
        using var response = await client.GetAsync($"{path}?f=json{query}");
        await VerifyAnswerAsync($"GET {path}", response, expected);
    }

    private static async Task VerifyAnswerAsync(string request, HttpResponseMessage response, RouteAnswer expected)
    {
        using var scope = new AssertionScope(request);
        expected.Verify(await response.ReadGeoServicesSuccessAsync());
    }

    private static IEnumerable<string?> NamesOf(JsonElement entries)
        => entries.EnumerateArray().Select(static entry => entry.GetProperty("name").GetString());

    private static void VerifyStatistics(JsonElement statistics)
    {
        var band = statistics.EnumerateArray().Should().ContainSingle().Subject;
        band.GetProperty("min").GetDouble().Should().Be(0);
        band.GetProperty("max").GetDouble().Should().Be(255);
        band.GetProperty("mean").GetDouble().Should().Be(128);
        band.GetProperty("standardDeviation").GetDouble().Should().Be(45);
    }

    private static void VerifyHistogram(JsonElement histograms)
    {
        var band = histograms.EnumerateArray().Should().ContainSingle().Subject;
        band.GetProperty("size").GetInt32().Should().Be(4);
        band.GetProperty("min").GetDouble().Should().Be(0);
        band.GetProperty("max").GetDouble().Should().Be(255);
        band.GetProperty("counts").EnumerateArray().Select(static count => count.GetInt64()).Should().Equal(10, 20, 30, 40);
    }

    // The substitute store samples the pixels 1, 2, 3 and 4: mean 10/4, sample covariance 5/3.
    private static void VerifyWaterSignature(JsonElement answer)
    {
        var signature = answer.GetProperty("classStatistics").EnumerateArray().Should().ContainSingle().Subject;
        signature.GetProperty("classId").GetInt32().Should().Be(1);
        signature.GetProperty("name").GetString().Should().Be("water");
        signature.GetProperty("count").GetInt64().Should().Be(4);
        signature.GetProperty("mean")[0].GetDouble().Should().BeApproximately(10.0 / 4.0, 1e-9);
        signature.GetProperty("covarianceMatrix")[0][0].GetDouble().Should().BeApproximately(5.0 / 3.0, 1e-9);
    }

    private static void VerifyWorldBoundary(JsonElement answer)
    {
        var shape = answer.GetProperty("shape");
        shape.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(4326);
        var ring = shape.GetProperty("rings").EnumerateArray().Should().ContainSingle().Subject;
        ring.GetArrayLength().Should().Be(5);
        ring.EnumerateArray().Select(static corner => (X: corner[0].GetDouble(), Y: corner[1].GetDouble())).Distinct()
            .Should().BeEquivalentTo([(-180d, -90d), (-180d, 90d), (180d, 90d), (180d, -90d)]);
        const double sphereArea = 4 * Math.PI * 6_371_008.8 * 6_371_008.8;
        answer.GetProperty("area").GetDouble().Should().BeInRange(sphereArea * 0.99, sphereArea * 1.01);
    }

    private static void VerifyWorldExtent(JsonElement extent)
    {
        string[] sides = ["xmin", "ymin", "xmax", "ymax"];
        sides.Select(side => extent.GetProperty(side).GetDouble()).Should().Equal(-180, -90, 180, 90);
        extent.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(4326);
    }

    private static void VerifyLocation(JsonElement location, double x, double y)
    {
        location.GetProperty("x").GetDouble().Should().Be(x);
        location.GetProperty("y").GetDouble().Should().Be(y);
    }
}
