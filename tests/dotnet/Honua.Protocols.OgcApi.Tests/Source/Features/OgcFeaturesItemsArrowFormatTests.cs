// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Protocol(TestProtocols.OgcApiFeatures)]
[Operation(Operations.Query)]
[Collection("Database")]
public sealed class OgcFeaturesItemsArrowFormatTests(OgcFeaturesItemsTestsFixture fixture)
    : IClassFixture<OgcFeaturesItemsTestsFixture>
{
    private readonly WebAppFixture _fixture = fixture.App;

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_WithArrowFormat_Returns400ListingSupportedFormats()
    {
        using var response = await _fixture.Client.GetAsync(
            $"/ogc/features/collections/{WebAppFixture.TestLayerId}/items?f=arrow");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var document = JsonDocument.Parse(body);
        var detail = document.RootElement.GetProperty("detail").GetString()!;
        detail.Should().Contain("Unsupported format 'arrow'");
        detail.Should().Contain("Supported formats:");
        detail.Should().Contain("geojson").And.Contain("json").And.Contain("gml").And.Contain("csv").And.Contain("html");
    }

    [IntegrationTheory]
    [InlineData("collections/{0}")]
    [InlineData("collections/{0}/items")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task CollectionAndItems_DoNotAdvertiseArrowFormat(string routeTemplate)
    {
        var path = $"/ogc/features/{string.Format(System.Globalization.CultureInfo.InvariantCulture, routeTemplate, WebAppFixture.TestLayerId)}";
        using var response = await _fixture.Client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var links = document.RootElement.GetProperty("links").EnumerateArray().ToArray();

        links.Any(static link =>
                link.GetProperty("href").GetString()!.Contains("f=arrow", StringComparison.OrdinalIgnoreCase) ||
                (link.TryGetProperty("type", out var type) &&
                 type.GetString()!.Contains("arrow", StringComparison.OrdinalIgnoreCase)))
            .Should()
            .BeFalse("collection links should not advertise Arrow");
        links.Select(static link => link.TryGetProperty("type", out var type) ? type.GetString() : null)
            .Should()
            .Contain([MediaTypes.GeoJson, MediaTypes.Json, MediaTypes.Gml, MediaTypes.Csv, MediaTypes.Html]);
    }
}
