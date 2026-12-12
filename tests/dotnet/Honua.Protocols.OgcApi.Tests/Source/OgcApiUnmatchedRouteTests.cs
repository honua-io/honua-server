// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api;

[Protocol(TestProtocols.OgcApiFeatures)]
[Operation(Operations.ErrorHandling)]
[Collection("Database")]
public sealed class OgcApiUnmatchedRouteTests(OgcFeaturesErrorHandlingTestsFixture fixture)
    : IClassFixture<OgcFeaturesErrorHandlingTestsFixture>
{
    private readonly HttpClient _client = fixture.App.Client;

    [IntegrationTheory]
    [InlineData("/ogc/features/collections/any/nope")]
    [InlineData("/ogc/features/collections/any/items/1/x")]
    [InlineData("/ogc/tiles/collections/any/nope")]
    [InlineData("/ogc/processes/nope")]
    [Endpoint("GET /ogc/features/{**path} unknown resource")]
    [Endpoint("GET /ogc/tiles/{**path} unknown resource")]
    [Endpoint("GET /ogc/processes/{**path} unknown resource")]
    public async Task Get_UnmatchedPath_ReturnsProblemNotFound(string path)
    {
        var response = await _client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertProblemAsync(response, 404);
    }

    [IntegrationTheory]
    [InlineData("/ogc/tiles/collections/any/tiles/WebMercatorQuad/1/0/x")]
    [InlineData("/ogc/tiles/tiles/WebMercatorQuad/1/y/0")]
    [Endpoint("GET /ogc/tiles/{**path} malformed tile row or column")]
    public async Task Get_NonIntegerTileRowOrColumn_ReturnsProblemBadRequest(string path)
    {
        var response = await _client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertProblemAsync(response, 400);
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/{**path} unsupported method")]
    public async Task Delete_OnReadOnlyPath_ReturnsProblemMethodNotAllowedWithAllow()
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/ogc/features/conformance");

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.Should().Contain("GET");
        await AssertProblemAsync(response, 405);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, int status)
    {
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("status").GetInt32().Should().Be(status);
        problem.RootElement.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();
    }
}
