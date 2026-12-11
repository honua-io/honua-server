// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
[Operation(Operations.ErrorHandling)]
public sealed class ODataRouteErrorTests(ODataProHost host) : IClassFixture<ODataProHost>
{
    private readonly HttpClient _client = host.Fixture.Client;

    [IntegrationTheory]
    [InlineData("/odata/Layers(abc)")]
    [InlineData("/odata/Features(LayerId=abc,ObjectId=1)")]
    [InlineData("/odata/Layers(0)/Features(abc)")]
    [Endpoint("GET /odata/{**path} malformed key")]
    public async Task Get_MalformedKey_ReturnsODataBadRequest(string path)
    {
        var response = await _client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertODataErrorAsync(response, "BadRequest");
    }

    [IntegrationTheory]
    [InlineData("/odata/Nope")]
    [InlineData("/odata/Layers(0)/Nope")]
    [Endpoint("GET /odata/{**path} unknown resource")]
    public async Task Get_UnknownResource_ReturnsODataNotFound(string path)
    {
        var response = await _client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        await AssertODataErrorAsync(response, "ResourceNotFound");
    }

    [IntegrationTheory]
    [InlineData("DELETE", "/odata/Layers(0)")]
    [InlineData("POST", "/odata/Layers")]
    [Endpoint("DELETE /odata/Layers({layerId}) read-only entity set")]
    public async Task UnsupportedMethod_OnReadOnlyEntitySet_ReturnsMethodNotAllowedWithAllow(string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.Should().Equal("GET");
        await AssertODataErrorAsync(response, "MethodNotAllowed");
    }

    [IntegrationTheory]
    [InlineData("/odata/Layers")]
    [InlineData("/odata/Layers(0)")]
    [Endpoint("GET /odata/Layers with a non-JSON Accept")]
    public async Task Get_WithXmlOnlyAccept_ReturnsNotAcceptable(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
        await AssertODataErrorAsync(response, "NotAcceptable");
    }

    [IntegrationTheory]
    [InlineData("/odata/Layers(0)?$format=json")]
    [InlineData("/odata/Layers(0)?format=json")]
    [Endpoint("GET /odata/Layers({layerId}) with a format override")]
    public async Task Get_WithFormatOverrideAndXmlAccept_ReturnsJson(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
    }

    private static async Task AssertODataErrorAsync(HttpResponseMessage response, string expectedCode)
    {
        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        var error = document.RootElement.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be(expectedCode, content);
        error.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
    }
}
