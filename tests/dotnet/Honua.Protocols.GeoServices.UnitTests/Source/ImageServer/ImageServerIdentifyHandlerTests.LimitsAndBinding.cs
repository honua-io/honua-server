// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

public partial class ImageServerIdentifyHandlerTests
{
    [UnitTest]
    [Operation(Operations.Identify)]
    public async Task IdentifyAsync_PolygonJsonLongerThan1000Chars_ReturnsOkAtCentroid()
    {
        SetupSuccessfulIdentify();
        var polygonJson = BuildPolygonRingJson((10d, 20d), radius: 1d, vertexCount: 60);
        polygonJson.Length.Should().BeGreaterThan(1000);

        var context = CreateImageServerContext();
        var request = CreateRequest(polygonJson, sr: "4326", geometryType: "esriGeometryPolygon");
        var result = await _handler.IdentifyAsync(context, 1, request);

        result.Should().BeOfType<JsonHttpResult<IdentifyResponse>>();
        await _rasterStore.Received(1).IdentifyAsync(
            1,
            100,
            Arg.Is<double>(x => Math.Abs(x - 10d) < 1e-6),
            Arg.Is<double>(y => Math.Abs(y - 20d) < 1e-6),
            4326,
            Arg.Any<RasterIdentifyRendering?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Identify)]
    public async Task IdentifyAsync_GeometryExceedingConfiguredMaxSize_ReturnsSizeLimitError()
    {
        SetupSuccessfulIdentify();
        var polygonJson = BuildPolygonRingJson((10d, 20d), radius: 1d, vertexCount: 80);
        polygonJson.Length.Should().BeGreaterThan(2048);

        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray<string>.Empty);
        var context = ImageServerTestFixtures.CreateContext(
            "/rest/services/1/ImageServer/identify",
            services =>
            {
                services.AddSingleton(masks);
                services.AddSingleton<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions
                {
                    Geometry = new GeometryLimits { MaxGeometrySize = 2048 },
                }));
            });

        var request = CreateRequest(polygonJson, sr: "4326", geometryType: "esriGeometryPolygon");
        var result = await _handler.IdentifyAsync(context, 1, request);

        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        var error = doc.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(StatusCodes.Status400BadRequest);
        error.GetProperty("details")[0].GetString().Should().Contain("maximum").And.NotBe("Invalid geometry coordinates");
    }

    [UnitTest]
    [Operation(Operations.Identify)]
    public void IdentifyGeometryMetadata_PointLiteralAndVertexBudget_AcceptsLiteralAndBoundsVertices()
    {
        var metadata = GeoServicesIdentifyGeometryMetadata.Instance;

        metadata.Validate("{x: 10, y: 20}", maxVertices: 1).Should().BeNull();
        metadata.Validate("10,20", maxVertices: 1).Should().BeNull();
        metadata.Validate(BuildPolygonRingJson((10d, 20d), radius: 1d, vertexCount: 60), maxVertices: 60)
            .Should().Contain("MaxVerticesPerGeometry");
    }

    [UnitTheory]
    [Operation(Operations.Identify)]
    [InlineData("Identify", "0.5", 0.5)]
    [InlineData("Identify", "10,10", 10.0)]
    [InlineData("Identify", "{\"x\":15,\"y\":25}", 20.0)]
    [InlineData("IdentifyByService", "0.5", 0.5)]
    [InlineData("IdentifyByService", "10,10", 10.0)]
    [InlineData("IdentifyByService", "{\"x\":15,\"y\":25}", 20.0)]
    public async Task IdentifyGetEndpoint_WithDecimalPairOrJsonPixelSize_SucceedsAndEchoesPixelSize(
        string endpointMethodName,
        string rawPixelSize,
        double expectedPixelSize)
    {
        SetupSuccessfulIdentify();
        var method = typeof(ImageServerEndpoints).GetMethod(
            endpointMethodName,
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var context = CreateIdentifyGetEndpointContext(endpointMethodName, rawPixelSize);

        var created = RequestDelegateFactory.Create(
            method,
            targetFactory: null,
            new RequestDelegateFactoryOptions { ServiceProvider = context.RequestServices });
        await created.RequestDelegate(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(context.Response.Body);
        json.RootElement.TryGetProperty("error", out var error).Should().BeFalse(error.ToString());
        json.RootElement.GetProperty("properties").GetProperty("PixelSize").GetDouble()
            .Should().BeApproximately(expectedPixelSize, 1e-9);
    }

    private DefaultHttpContext CreateIdentifyGetEndpointContext(string endpointMethodName, string rawPixelSize)
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray<string>.Empty);
        var resolver = Substitute.For<IImageServerLayerResolver>();
        var resolution = new ImageServerLayerResolution(1, "publication-1", 1, null);
        resolver.ValidateLayerAsync(1, Arg.Any<HttpContext>(), AuthorizationOperation.Query, Arg.Any<CancellationToken>())
            .Returns(resolution);
        resolver.ResolveFirstAccessibleLayerAsync("imagery", Arg.Any<HttpContext>(), AuthorizationOperation.Query, Arg.Any<CancellationToken>(), false)
            .Returns(resolution);

        var isNumeric = endpointMethodName == "Identify";
        var context = ImageServerTestFixtures.CreateContext(
            isNumeric ? "/rest/services/1/ImageServer/identify" : "/rest/services/imagery/ImageServer/identify",
            services =>
            {
                services.AddSingleton(masks);
                services.AddSingleton(resolver);
                services.AddSingleton(_handler);
            });
        context.Request.Method = HttpMethods.Get;
        context.Request.RouteValues[isNumeric ? "id" : "serviceId"] = isNumeric ? "1" : "imagery";
        context.Request.QueryString = new QueryString(
            $"?geometry=10,20&pixelSize={Uri.EscapeDataString(rawPixelSize)}&f=json");
        return context;
    }

    private static string BuildPolygonRingJson((double X, double Y) center, double radius, int vertexCount)
    {
        var sb = new StringBuilder();
        sb.Append("{\"rings\":[[");
        for (var i = 0; i <= vertexCount; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            var angle = 2.0 * Math.PI * (i % vertexCount) / vertexCount;
            var x = center.X + (radius * Math.Cos(angle));
            var y = center.Y + (radius * Math.Sin(angle));
            sb.Append('[');
            sb.Append(x.ToString("R", CultureInfo.InvariantCulture));
            sb.Append(',');
            sb.Append(y.ToString("R", CultureInfo.InvariantCulture));
            sb.Append(']');
        }

        sb.Append("]],\"spatialReference\":{\"wkid\":4326}}");
        return sb.ToString();
    }
}
