// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.Stac.ComponentTests;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Stac;

[Protocol(TestProtocols.Stac)]
public sealed class StacCatalogTests : IClassFixture<StacComponentFixture>
{
    private readonly StacComponentFixture _fixture;

    public StacCatalogTests(StacComponentFixture fixture) => _fixture = fixture;

    [IntegrationTest]
    [Operation(Operations.StacCatalog)]
    [Endpoint("GET /stac")]
    public async Task GetCatalog_ReturnsValidStacCatalog()
    {
        var response = await _fixture.Client.GetAsync("/stac");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType
            .Should().Be("application/json");

        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);

        json.RootElement.GetProperty("type").GetString().Should().Be("Catalog");
        json.RootElement.GetProperty("id").GetString().Should().NotBeNullOrEmpty();
        json.RootElement.GetProperty("stac_version").GetString().Should().Be("1.0.0");
        json.RootElement.GetProperty("description").GetString().Should().NotBeNullOrEmpty();
        json.RootElement.GetProperty("links").EnumerateArray().Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.StacCatalog)]
    [Endpoint("GET /stac")]
    public async Task GetCatalog_ReturnsStrongETagAndSupportsConditionalRequest()
    {
        var firstResponse = await _fixture.Client.GetAsync("/stac");

        firstResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        firstResponse.Headers.ETag.Should().NotBeNull();
        firstResponse.Headers.ETag!.IsWeak.Should().BeFalse();
        firstResponse.Headers.ETag!.Tag.Should().NotBeNullOrWhiteSpace();

        using var conditionalRequest = new HttpRequestMessage(HttpMethod.Get, "/stac");
        conditionalRequest.Headers.TryAddWithoutValidation("If-None-Match", firstResponse.Headers.ETag.ToString());

        var secondResponse = await _fixture.Client.SendAsync(conditionalRequest);

        secondResponse.StatusCode.Should().Be(HttpStatusCode.NotModified);
    }

    [IntegrationTest]
    [Operation(Operations.StacCatalog)]
    [Endpoint("GET /stac")]
    public async Task GetCatalog_ContainsConformanceClasses()
    {
        var response = await _fixture.Client.GetAsync("/stac");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);

        var conformsTo = json.RootElement.GetProperty("conformsTo")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .ToList();

        conformsTo.Should().BeEquivalentTo(
            ExpectedConformanceClasses,
            "honua-server#4425: the landing page declares fourteen conformance classes and the " +
            "tests asserted three, so nine were never checked — dropping or misspelling one is a " +
            "public compliance claim that no longer matches the runtime");
    }

    private static readonly string[] ExpectedConformanceClasses =
    [
        // STAC API core + extensions.
        "https://api.stacspec.org/v1.0.0/core",
        "https://api.stacspec.org/v1.0.0/item-search",
        "https://api.stacspec.org/v1.0.0/ogcapi-features",
        "https://api.stacspec.org/v1.0.0/collections",
        "https://api.stacspec.org/v1.0.0/item-search#fields",
        "https://api.stacspec.org/v1.0.0/item-search#sort",
        "https://api.stacspec.org/v1.0.0/item-search#filter",
        // OGC API - Features Part 1, required by STAC API - Features.
        "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/core",
        "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/oas30",
        "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/geojson",
        // OGC API - Features Part 3 / CQL2, required by the Filter extension.
        "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/filter",
        "http://www.opengis.net/spec/cql2/1.0/conf/basic-cql2",
        "http://www.opengis.net/spec/cql2/1.0/conf/cql2-text",
        "http://www.opengis.net/spec/cql2/1.0/conf/cql2-json"
    ];

    [IntegrationTest]
    [Operation(Operations.StacCatalog)]
    [Endpoint("GET /stac")]
    public async Task GetCatalog_HasSearchAndCollectionsLinks()
    {
        var response = await _fixture.Client.GetAsync("/stac");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);

        var links = json.RootElement.GetProperty("links")
            .EnumerateArray()
            .Select(l => l.GetProperty("rel").GetString()!)
            .ToList();

        links.Should().Contain("self");
        links.Should().Contain("root");
        links.Should().Contain("search");
        links.Should().Contain("data");
    }

    [IntegrationTest]
    [Operation(Operations.StacCatalog)]
    [Endpoint("GET /stac")]
    public async Task GetCatalog_AdvertisesValidatorRequiredHypermediaLinks()
    {
        var response = await _fixture.Client.GetAsync("/stac");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);

        var links = json.RootElement.GetProperty("links")
            .EnumerateArray()
            .ToArray();

        links.Should().Contain(link =>
            link.GetProperty("rel").GetString() == "service-desc" &&
            link.GetProperty("href").GetString()!.EndsWith("/stac/openapi.json", StringComparison.Ordinal));
        links.Should().Contain(link =>
            link.GetProperty("rel").GetString() == "service-doc");
        links.Should().Contain(link =>
            link.GetProperty("rel").GetString() == "conformance" &&
            link.GetProperty("href").GetString()!.EndsWith("/stac/conformance", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.StacCatalog)]
    [Endpoint("GET /stac")]
    public async Task GetCatalog_AdvertisesQueryablesRelLink()
    {
        var response = await _fixture.Client.GetAsync("/stac");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);

        json.RootElement.GetProperty("links")
            .EnumerateArray()
            .Should()
            .Contain(link =>
                link.GetProperty("rel").GetString() == "http://www.opengis.net/def/rel/ogc/1.0/queryables" &&
                link.GetProperty("href").GetString()!.EndsWith("/stac/queryables", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.StacCatalog)]
    [Endpoint("GET /stac/conformance")]
    public async Task GetConformance_ReturnsStacConformanceClasses()
    {
        var response = await _fixture.Client.GetAsync("/stac/conformance");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);

        var conformsTo = json.RootElement.GetProperty("conformsTo")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .ToList();

        conformsTo.Should().BeEquivalentTo(
            ExpectedConformanceClasses,
            "/stac/conformance and the landing page must advertise the identical set");
        json.RootElement.GetProperty("links")
            .EnumerateArray()
            .Should()
            .Contain(link => link.GetProperty("rel").GetString() == "self");
    }

    [IntegrationTest]
    [Operation(Operations.StacCatalog)]
    [Endpoint("GET /stac/openapi.json")]
    public async Task GetOpenApiSpec_ReturnsStacApiDescription()
    {
        var response = await _fixture.Client.GetAsync("/stac/openapi.json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);

        json.RootElement.GetProperty("openapi").GetString().Should().StartWith("3.");
        json.RootElement.GetProperty("paths").TryGetProperty("/stac", out _).Should().BeTrue();
        json.RootElement.GetProperty("paths").TryGetProperty("/stac/search", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.StacCatalog)]
    [Endpoint("GET /stac/openapi.json")]
    public async Task GetOpenApiSpec_DescribesEveryOperationsParametersBodyAndErrors()
    {
        using var json = JsonDocument.Parse(await _fixture.Client.GetStringAsync("/stac/openapi.json"));

        var root = json.RootElement;
        var operations = root.GetProperty("paths").EnumerateObject()
            .SelectMany(path => path.Value.EnumerateObject()).Select(operation => operation.Value).ToArray();
        operations.Should().AllSatisfy(operation =>
        {
            var responses = operation.GetProperty("responses");
            responses.GetProperty("200").TryGetProperty("content", out _).Should().BeTrue();
            responses.TryGetProperty("400", out _).Should().BeTrue();
        });
        operations.Select(operation => operation.GetProperty("operationId").GetString()).Should().OnlyHaveUniqueItems();

        var search = root.GetProperty("paths").GetProperty("/stac/search");
        var parameters = root.GetProperty("components").GetProperty("parameters");
        search.GetProperty("get").GetProperty("parameters").EnumerateArray()
            .Select(reference => parameters.GetProperty(reference.GetProperty("$ref").GetString()!.Split('/')[^1]).GetProperty("name").GetString())
            .Should().BeEquivalentTo(
                "limit", "offset", "bbox", "datetime", "intersects", "ids", "collections", "fields", "sortby", "filter", "filter-lang", "filter-crs");
        parameters.GetProperty("limit").GetProperty("schema").GetProperty("minimum").GetInt32().Should().Be(1);
        search.GetProperty("post").GetProperty("requestBody").GetProperty("required").GetBoolean().Should().BeTrue();
        root.GetProperty("components").GetProperty("schemas").GetProperty("searchBody").GetProperty("properties")
            .EnumerateObject().Select(member => member.Name).Should().Contain(["filter", "fields", "sortby", "token"]);
    }

    [IntegrationTest]
    [Operation(Operations.StacCatalog)]
    [Endpoint("GET /stac")]
    public async Task GetCatalog_EmitsBothGetAndPostSearchLinksWithMethodField()
    {
        var response = await _fixture.Client.GetAsync("/stac");

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(content);

        var searchLinks = json.RootElement.GetProperty("links")
            .EnumerateArray()
            .Where(l => l.TryGetProperty("rel", out var rel) &&
                        rel.GetString() == "search")
            .ToArray();

        searchLinks.Should().HaveCountGreaterOrEqualTo(2, "both GET and POST search links are required");

        searchLinks.Any(link => link.TryGetProperty("method", out var getMethod) && getMethod.GetString() == "GET")
            .Should().BeTrue("a rel=search link with method=GET must be present");

        searchLinks.Any(link => link.TryGetProperty("method", out var postMethod) && postMethod.GetString() == "POST")
            .Should().BeTrue("a rel=search link with method=POST must be present");
    }
}
