// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Domain;
using Honua.Protocols.GeoServices.ImageServer.Models;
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
        var polygonJson = BuildPolygonRingJson(centerX: 10d, centerY: 20d, radius: 1d, vertexCount: 60);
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
        var polygonJson = BuildPolygonRingJson(centerX: 10d, centerY: 20d, radius: 1d, vertexCount: 80);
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
        error.GetProperty("message").GetString().Should().Contain("maximum").And.NotBe("Invalid geometry coordinates");
    }

    private static string BuildPolygonRingJson(double centerX, double centerY, double radius, int vertexCount)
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
            var x = centerX + (radius * Math.Cos(angle));
            var y = centerY + (radius * Math.Sin(angle));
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
