// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Stac;

[Collection("Database")]
[Protocol(TestProtocols.Stac)]
public sealed class StacSearchBodyErrorTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync() => await _fixture.InitializeAsync();
    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    [InlineData("""{"collections":"141"}""", "Search member 'collections' must be an array of strings.")]
    [InlineData("""{"collections":[141]}""", "Search member 'collections' must be an array of strings.")]
    [InlineData("""{"bbox":"1,2,3,4"}""", "Search member 'bbox' must be an array of 4 or 6 numbers.")]
    [InlineData("""{"limit":true}""", "Search member 'limit' must be an integer.")]
    [InlineData("""{"datetime":5}""", "Search member 'datetime' must be a string.")]
    [InlineData("""{"collections":["141"],"limit":5,"sortby":"x"}""", "Search member 'sortby' must be an array of objects with field and direction.")]
    [InlineData("""{"filter-lang":7}""", "Search member 'filter-lang' must be a string.")]
    [InlineData("""{"collections":["141"],"query":{"cloud_cover":{"lt":10}}}""", "Unknown search member 'query'.")]
    [InlineData("""{"colections":["141"]}""", "Unknown search member 'colections'.")]
    [InlineData("not json", "The search request body is not valid JSON.")]
    public async Task SearchPost_WithMistypedBody_ReturnsProblemNamingTheMember(string body, string expectedDetail)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        var response = await _fixture.Client.PostAsync("/stac/search", content);

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        JsonElement.Parse(text).GetProperty("detail").GetString().Should().Be(expectedDetail);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_BindsWithTheWebJsonDefaults()
    {
        const string body = """{"Collections":["no-such-collection"],"limit":"1"}""";
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        var response = await _fixture.Client.PostAsync("/stac/search", content);

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        JsonElement.Parse(text).GetProperty("features").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_WithNonJsonContentType_ReturnsUnsupportedMediaTypeProblem()
    {
        using var content = new StringContent("collections=141", Encoding.UTF8, "text/plain");

        var response = await _fixture.Client.PostAsync("/stac/search", content);

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType, text);
        JsonElement.Parse(text).GetProperty("detail").GetString()
            .Should().Be("Content type 'text/plain; charset=utf-8' is not supported on '/stac/search'.");
    }

    [IntegrationTest]
    [Operation(Operations.StacSearch)]
    [Endpoint("POST /stac/search")]
    public async Task SearchPost_WithoutContentType_ReturnsUnsupportedMediaTypeProblem()
    {
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes("{}"));
        content.Headers.ContentType = null;

        var response = await _fixture.Client.PostAsync("/stac/search", content);

        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType, text);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        JsonElement.Parse(text).GetProperty("detail").GetString()
            .Should().Be("STAC search POST requests must use Content-Type 'application/json'.");
    }
}
