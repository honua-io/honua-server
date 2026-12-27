// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

// computePixelLocation accepts `geometries` as either a bare JSON array of points or the
// {"geometries":[...]} wrapper object.
[Protocol(TestProtocols.ImageServer)]
public sealed class ImageServerComputePixelLocationPayloadTests
{
    private const string Path = "/rest/services/1/ImageServer/computePixelLocation";

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputePixelLocationAsync_BareGeometriesArray_ReturnsPixelLocations()
    {
        var context = ImageServerTestFixtures.CreateContext(Path);

        var result = await CreateHandler().ComputePixelLocationAsync(
            context, 1, Values("""[{"x":10,"y":20},[11,21]]"""), CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        var response = await JsonSerializer.DeserializeAsync(
            context.Response.Body,
            ImageServerJsonContext.Default.ComputePixelLocationResponse);
        response!.Geometries.Should().HaveCount(2);
    }

    [UnitTheory]
    [Operation(Operations.Query)]
    [InlineData("5")]
    [InlineData("\"10,20\"")]
    [InlineData("true")]
    public async Task ComputePixelLocationAsync_ScalarGeometriesPayload_ReturnsBadRequest(string geometries)
    {
        var context = ImageServerTestFixtures.CreateContext(Path);

        var result = await CreateHandler().ComputePixelLocationAsync(
            context, 1, Values(geometries), CancellationToken.None);

        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(
            context, result, StatusCodes.Status400BadRequest);
    }

    [UnitTheory]
    [Operation(Operations.Query)]
    [InlineData("""[{"x":10,"y":20},"bad"]""")]
    [InlineData("""[{"x":10,"y":20},{"x":1}]""")]
    [InlineData("""{"geometries":[{"x":10,"y":20},42]}""")]
    public async Task ComputePixelLocationAsync_MixedValidAndInvalidPoints_ReturnsBadRequest(string geometries)
    {
        var context = ImageServerTestFixtures.CreateContext(Path);

        var result = await CreateHandler().ComputePixelLocationAsync(
            context, 1, Values(geometries), CancellationToken.None);

        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(
            context, result, StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ComputePixelLocationAsync_TooManyDistinctSourceSrids_ReturnsBadRequest()
    {
        var points = string.Join(
            ",",
            Enumerable.Range(0, 9).Select(i => $"{{\"x\":{i},\"y\":{i},\"spatialReference\":{{\"wkid\":{32601 + i}}}}}"));
        var context = ImageServerTestFixtures.CreateContext(Path);

        var result = await CreateHandler().ComputePixelLocationAsync(
            context, 1, Values($"[{points}]"), CancellationToken.None);

        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(
            context, result, StatusCodes.Status400BadRequest);
    }

    private static Dictionary<string, StringValues> Values(string geometries)
        => new()
        {
            ["geometries"] = geometries,
            ["spatialReference"] = "4326",
        };

    private static ImageServerCoordinateMetadataHandler CreateHandler()
    {
        var store = Substitute.For<IRasterStore>();
        store.GetPrimaryRasterInfoAsync(1, Arg.Any<CancellationToken>())
            .Returns(ImageServerTestFixtures.CreateWorldRgbRasterInfo());
        return new ImageServerCoordinateMetadataHandler(
            store,
            Substitute.For<IImageServerCatalogReader>(),
            NullLogger<ImageServerCoordinateMetadataHandler>.Instance);
    }
}
