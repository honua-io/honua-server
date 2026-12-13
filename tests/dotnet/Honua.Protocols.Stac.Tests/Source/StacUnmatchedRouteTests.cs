// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Stac;

[Protocol(TestProtocols.Stac)]
[Operation(Operations.ErrorHandling)]
[Collection("Database")]
public sealed class StacUnmatchedRouteTests(WebAppFixture fixture) : IClassFixture<WebAppFixture>
{
    [IntegrationTheory]
    [InlineData("/stac/nope")]
    [InlineData("/stac/collections/any/nope")]
    [InlineData("/stac/collections/any/items/1/x")]
    [Endpoint("GET /stac/{**path} unknown resource")]
    public async Task Get_UnmatchedPath_ReturnsProblemNotFound(string path)
    {
        var response = await fixture.Client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("status").GetInt32().Should().Be(404);
        problem.RootElement.GetProperty("detail").GetString().Should().Contain(path);
    }
}
