// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
[Operation(Operations.GetMetadata)]
public sealed class OgcFeaturesApiDescriptionTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync() => await _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /ogc/features")]
    [Endpoint("GET /ogc/features/api")]
    public async Task LandingPage_ServiceDocLink_LeadsToAPageForPeople()
    {
        using var landing = JsonDocument.Parse(await _fixture.Client.GetStringAsync("/ogc/features?f=json"));
        var link = landing.RootElement.GetProperty("links").EnumerateArray()
            .Single(candidate => candidate.GetProperty("rel").GetString() == "service-doc");

        using var page = await _fixture.Client.GetAsync(link.GetProperty("href").GetString());

        page.StatusCode.Should().Be(HttpStatusCode.OK);
        page.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        (await page.Content.ReadAsStringAsync()).Should().Contain("/collections/{collectionId}/items");
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/api")]
    public async Task ApiDefinition_EveryItemsOperation_NamesItsErrorResponses()
    {
        using var definition = JsonDocument.Parse(await _fixture.Client.GetStringAsync("/ogc/features/api"));

        var paths = definition.RootElement.GetProperty("paths");
        var items = paths.EnumerateObject().Single(path => path.Name.EndsWith("/collections/{collectionId}/items", StringComparison.Ordinal));
        items.Value.GetProperty("get").GetProperty("responses").EnumerateObject().Select(response => response.Name)
            .Should().Contain(["200", "400", "401", "403", "404", "406", "500", "503"]);
        paths.EnumerateObject().Should().Contain(path => path.Name.EndsWith("/query", StringComparison.Ordinal));
    }
}
