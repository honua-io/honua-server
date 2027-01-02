// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Styling;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Styling;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiStyles)]
public sealed class OgcStylesDepthTests : IAsyncLifetime
{
    private const string GlStyleMediaType = "application/vnd.mapbox.style+json";
    private const string GeoServicesDrawingInfoMediaType = "application/vnd.esri.drawinginfo+json";
    private const string SldMediaType = "application/vnd.ogc.sld+xml";

    private readonly WebAppFixture _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    // --- Content negotiation ---

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/styles/{styleId}")]
    public async Task GetStylesheet_AcceptEsriDrawingInfo_ReturnsBackGeneratedRenderer()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/ogc/styles/{Uri.EscapeDataString(styleId)}");
        request.Headers.TryAddWithoutValidation("Accept", GeoServicesDrawingInfoMediaType);

        var response = await client.SendAsync(request);

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(GeoServicesDrawingInfoMediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.ValueKind.Should().Be(JsonValueKind.Object);
        document.RootElement.TryGetProperty("renderer", out var renderer).Should().BeTrue(
            "the drawingInfo projection is back-generated from the canonical MapLibre style (ADR-0002)");
        renderer.ValueKind.Should().Be(JsonValueKind.Object);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/styles/{styleId}")]
    public async Task GetStylesheet_UnacceptableMediaType_Returns406()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/ogc/styles/{Uri.EscapeDataString(styleId)}");
        request.Headers.TryAddWithoutValidation("Accept", "text/html");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/styles/{styleId}")]
    public async Task GetStylesheet_UnmatchedTypeWithWildcard_FallsBackToMapLibre()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/ogc/styles/{Uri.EscapeDataString(styleId)}");
        request.Headers.TryAddWithoutValidation("Accept", "text/html, */*;q=0.1");

        var response = await client.SendAsync(request);

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(GlStyleMediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("version").GetInt32().Should().Be(8);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/styles/{styleId}")]
    public async Task GetStylesheet_QualityOrdering_PicksHighestQualityStylesheetType()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);
        var path = $"/ogc/styles/{Uri.EscapeDataString(styleId)}";

        // MapLibre carries the higher q-value: it must win over SLD.
        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation(
                "Accept",
                "application/vnd.ogc.sld+xml;q=0.4, application/vnd.mapbox.style+json;q=0.9");
            var response = await client.SendAsync(request);
            response.Be200Ok();
            response.Content.Headers.ContentType?.MediaType.Should().Be(GlStyleMediaType);
        }

        // Reversed q-values: SLD must win.
        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation(
                "Accept",
                "application/vnd.ogc.sld+xml;q=0.9, application/vnd.mapbox.style+json;q=0.4");
            var response = await client.SendAsync(request);
            response.Be200Ok();
            response.Content.Headers.ContentType?.MediaType.Should().Be(SldMediaType);
        }

        // A more-specific q=0 excludes GSR even though the wildcard accepts other
        // representations. MapLibre remains the server-preferred wildcard fallback.
        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation(
                "Accept",
                $"{GeoServicesDrawingInfoMediaType};q=0, */*;q=1");
            var response = await client.SendAsync(request);
            response.Be200Ok();
            response.Content.Headers.ContentType?.MediaType.Should().Be(GlStyleMediaType);
        }

        // application/json is an accepted request alias, not the emitted vendor media
        // type, so excluding only the alias must not override a wildcard GL style match.
        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation("Accept", "application/json;q=0, */*;q=1");
            var response = await client.SendAsync(request);
            response.Be200Ok();
            response.Content.Headers.ContentType?.MediaType.Should().Be(GlStyleMediaType);
        }

        // A positive exact JSON alias outranks a lower-quality application wildcard.
        // The wildcard must not overwrite the alias before the GSR candidate is ranked.
        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation(
                "Accept",
                $"application/json;q=1, application/*;q=0.1, {GeoServicesDrawingInfoMediaType};q=0.5");
            var response = await client.SendAsync(request);
            response.Be200Ok();
            response.Content.Headers.ContentType?.MediaType.Should().Be(GlStyleMediaType);
        }

        // An explicit exclusion of the emitted GL style representation is more specific
        // than its JSON compatibility alias, so the acceptable GSR representation wins.
        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation(
                "Accept",
                $"application/json;q=1, {GlStyleMediaType};q=0, {GeoServicesDrawingInfoMediaType};q=0.5");
            var response = await client.SendAsync(request);
            response.Be200Ok();
            response.Content.Headers.ContentType?.MediaType.Should().Be(GeoServicesDrawingInfoMediaType);
        }

        // A versioned SLD range is more specific than the same unversioned media type.
        // Its q=0 exclusion vetoes SLD 1.0 only; the unversioned range still accepts
        // SLD 1.1, which outranks the lower-quality GSR representation.
        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation(
                "Accept",
                $"{SldMediaType};version=1.0;q=0, {SldMediaType};q=1, {GeoServicesDrawingInfoMediaType};q=0.5");
            var response = await client.SendAsync(request);
            response.Be200Ok();
            response.Content.Headers.ContentType?.MediaType.Should().Be(SldMediaType);
            (await response.Content.ReadAsStringAsync()).Should().Contain("version=\"1.1.0\"");
        }

        // The symmetric exclusion leaves SLD 1.0 available through the generic range.
        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation(
                "Accept",
                $"{SldMediaType};version=1.1;q=0, {SldMediaType};q=1");
            var response = await client.SendAsync(request);
            response.Be200Ok();
            (await response.Content.ReadAsStringAsync()).Should().Contain("version=\"1.0.0\"");
        }

        // Parameters that are not present on an emitted representation do not match it.
        // They cannot override an explicit exclusion of the actual representation.
        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation(
                "Accept",
                $"{GlStyleMediaType};profile=unsupported;q=1, {GlStyleMediaType};q=0");
            (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
        }

        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation(
                "Accept",
                $"{GeoServicesDrawingInfoMediaType};profile=unsupported;q=1, {GeoServicesDrawingInfoMediaType};q=0");
            (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
        }

        // Unsupported SLD versions match neither emitted SLD representation. They do
        // not exclude the supported unversioned fallback or win with a positive q-value.
        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation(
                "Accept",
                $"{SldMediaType};version=2.0;q=0, {SldMediaType};q=1");
            var response = await client.SendAsync(request);
            response.Be200Ok();
            response.Content.Headers.ContentType?.MediaType.Should().Be(SldMediaType);
        }

        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation(
                "Accept",
                $"{SldMediaType};version=2.0;q=1, {GeoServicesDrawingInfoMediaType};q=0.5");
            var response = await client.SendAsync(request);
            response.Be200Ok();
            response.Content.Headers.ContentType?.MediaType.Should().Be(GeoServicesDrawingInfoMediaType);
        }

        // HTTP media type tokens are case-insensitive for both aliases and concrete
        // vendor representations.
        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation("Accept", "Application/Vnd.Esri.DrawingInfo+Json");
            var response = await client.SendAsync(request);
            response.Be200Ok();
            response.Content.Headers.ContentType?.MediaType.Should().Be(GeoServicesDrawingInfoMediaType);
        }

        // The responses are emitted as UTF-8, so a charset=utf-8 media-range parameter
        // matches the representation instead of disqualifying it the way an unknown
        // parameter does. Case is insignificant for the charset token as well.
        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation("Accept", $"{GeoServicesDrawingInfoMediaType}; charset=UTF-8");
            var response = await client.SendAsync(request);
            response.Be200Ok();
            response.Content.Headers.ContentType?.MediaType.Should().Be(GeoServicesDrawingInfoMediaType);
        }

        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation("Accept", "application/json; charset=utf-8");
            var response = await client.SendAsync(request);
            response.Be200Ok();
            response.Content.Headers.ContentType?.MediaType.Should().Be(GlStyleMediaType);
        }

        // A charset the server never emits does not match, so it cannot outrank an
        // explicit exclusion of the same representation.
        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation(
                "Accept",
                $"{GeoServicesDrawingInfoMediaType};charset=iso-8859-1;q=1, {GeoServicesDrawingInfoMediaType};q=0");
            (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
        }

        // Without an acceptable fallback, q=0 means the representation is rejected.
        using (var request = new HttpRequestMessage(HttpMethod.Get, path))
        {
            request.Headers.TryAddWithoutValidation("Accept", $"{GeoServicesDrawingInfoMediaType};q=0");
            (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/styles/{styleId}")]
    public async Task GetStylesheet_AcceptApplicationJson_ReturnsMapLibreAlias()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/ogc/styles/{Uri.EscapeDataString(styleId)}");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        var response = await client.SendAsync(request);

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(GlStyleMediaType);
    }

    // --- Manage-styles error contracts ---

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task PutStyle_UnsupportedContentType_Returns415()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);

        using var content = new StringContent("body=1", Encoding.UTF8, "text/plain");
        var response = await client.PutAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}", content);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/styles")]
    public async Task PostStyle_EsriDrawingInfoContentType_Returns415()
    {
        // POST (create) deliberately accepts only MapLibre JSON; the GSR
        // drawingInfo request encoding is a PUT-only capability.
        var client = _fixture.CreateAdminClient();

        using var content = new StringContent(SimpleRendererDrawingInfoJson, Encoding.UTF8, GeoServicesDrawingInfoMediaType);
        var response = await client.PostAsync("/ogc/styles", content);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [IntegrationTheory]
    [InlineData("APPLICATION/JSON")]
    [InlineData("Application/Vnd.Mapbox.Style+Json")]
    [Operation(Operations.Create)]
    [Operation(Operations.Update)]
    [Endpoint("POST /ogc/styles")]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task PostAndPutStyle_WithUppercaseContentType_Succeeds(string contentType)
    {
        var client = _fixture.CreateAdminClient();
        var styleId = $"upper-ct-{Guid.NewGuid():N}";
        var body = BuildDefaultStyleJson();

        using var postContent = new StringContent(body, Encoding.UTF8);
        postContent.Headers.Remove("Content-Type");
        postContent.Headers.TryAddWithoutValidation("Content-Type", contentType);
        using var postRequest = new HttpRequestMessage(HttpMethod.Post, "/ogc/styles") { Content = postContent };
        postRequest.Headers.TryAddWithoutValidation("X-Style-Id", styleId);
        var postResponse = await client.SendAsync(postRequest);
        postResponse.StatusCode.Should().Be(HttpStatusCode.Created, await postResponse.Content.ReadAsStringAsync());

        using var putContent = new StringContent(body, Encoding.UTF8);
        putContent.Headers.Remove("Content-Type");
        putContent.Headers.TryAddWithoutValidation("Content-Type", contentType);
        var putResponse = await client.PutAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}", putContent);
        putResponse.StatusCode.Should().Be(HttpStatusCode.NoContent, await putResponse.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task PutStyle_EmptyBody_Returns400()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);

        using var content = new StringContent(string.Empty, Encoding.UTF8, GlStyleMediaType);
        var response = await client.PutAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/styles")]
    public async Task PostStyle_EmptyBody_Returns400()
    {
        var client = _fixture.CreateAdminClient();

        using var content = new StringContent(string.Empty, Encoding.UTF8, GlStyleMediaType);
        var response = await client.PostAsync("/ogc/styles", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/styles")]
    public async Task PostStyle_MalformedJson_Returns400()
    {
        var client = _fixture.CreateAdminClient();

        using var content = new StringContent("{ this is not json", Encoding.UTF8, GlStyleMediaType);
        var response = await client.PostAsync("/ogc/styles", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/styles")]
    public async Task PostStyle_NonObjectRoot_Returns400()
    {
        var client = _fixture.CreateAdminClient();

        using var content = new StringContent("[1, 2, 3]", Encoding.UTF8, GlStyleMediaType);
        var response = await client.PostAsync("/ogc/styles", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/styles")]
    public async Task PostStyle_MissingVersion_LenientCreates_StrictRejects()
    {
        // Standalone catalog styles are deliberately validated weaker than layer-bound
        // styles: a recognizable MapLibre document can omit version unless strict handling
        // is requested. Plain application/json remains supported for this lenient path.
        var client = _fixture.CreateAdminClient();
        const string lenientMapLibre = "{\"layers\":[{\"id\":\"background\",\"type\":\"background\"}]}";

        var lenientId = $"lenient-{Guid.NewGuid():N}";
        using (var content = new StringContent(lenientMapLibre, Encoding.UTF8, "application/json"))
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/ogc/styles") { Content = content })
        {
            request.Headers.TryAddWithoutValidation("X-Style-Id", lenientId);
            var response = await client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        using (var content = new StringContent(lenientMapLibre, Encoding.UTF8, GlStyleMediaType))
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/ogc/styles") { Content = content })
        {
            request.Headers.TryAddWithoutValidation("X-Style-Id", $"strict-{Guid.NewGuid():N}");
            request.Headers.TryAddWithoutValidation("Prefer", "handling=strict");
            var response = await client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/styles")]
    public async Task PostStyle_DrawingInfoAsApplicationJson_Returns400WithoutCreatingStyle()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = $"drawing-info-{Guid.NewGuid():N}";
        using var content = new StringContent(SimpleRendererDrawingInfoJson, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ogc/styles") { Content = content };
        request.Headers.TryAddWithoutValidation("X-Style-Id", styleId);

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using (var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            problem.RootElement.GetProperty("detail").GetString().Should().Contain(GeoServicesDrawingInfoMediaType);
            problem.RootElement.GetProperty("detail").GetString().Should().Contain("submit a standalone MapLibre style");
        }

        (await client.GetAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task PutStyle_DrawingInfoAsApplicationJson_Returns400WithoutReplacingCanonicalMapLibre()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await CreateStandaloneStyleAsync(client);
        var path = $"/ogc/styles/{Uri.EscapeDataString(styleId)}";
        using var content = new StringContent(SimpleRendererDrawingInfoJson, Encoding.UTF8, "application/json");

        var response = await client.PutAsync(path, content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using (var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            problem.RootElement.GetProperty("detail").GetString().Should().Contain(GeoServicesDrawingInfoMediaType);
        }

        var storedResponse = await client.GetAsync(path);
        storedResponse.Be200Ok();
        using var stored = JsonDocument.Parse(await storedResponse.Content.ReadAsStringAsync());
        stored.RootElement.TryGetProperty("renderer", out _).Should().BeFalse();
        stored.RootElement.GetProperty("version").GetInt32().Should().Be(8);
        stored.RootElement.GetProperty("layers").GetArrayLength().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task PutStyle_UnknownStyleId_Returns404()
    {
        var client = _fixture.CreateAdminClient();

        using var content = new StringContent(BuildDefaultStyleJson(), Encoding.UTF8, GlStyleMediaType);
        var response = await client.PutAsync($"/ogc/styles/missing-{Guid.NewGuid():N}", content);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task PutStyle_MalformedJson_Returns400()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);

        using var content = new StringContent("{ broken", Encoding.UTF8, GlStyleMediaType);
        var response = await client.PutAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // --- GSR drawingInfo round trips through PUT ---

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task PutStyle_EsriDrawingInfo_SimpleRenderer_RoundTripsThroughCanonicalMapLibre()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);
        var path = $"/ogc/styles/{Uri.EscapeDataString(styleId)}";

        using (var content = new StringContent(SimpleRendererDrawingInfoJson, Encoding.UTF8, GeoServicesDrawingInfoMediaType))
        {
            var putResponse = await client.PutAsync(path, content);
            putResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
            putResponse.Headers.Contains("X-Style-Unsupported-Symbolizers").Should().BeFalse(
                "a simple marker renderer converts to MapLibre without loss");
        }

        // Canonical read-back: the stored style is MapLibre (ADR-0002).
        var mapLibreResponse = await client.GetAsync(path);
        mapLibreResponse.Be200Ok();
        mapLibreResponse.Content.Headers.ContentType?.MediaType.Should().Be(GlStyleMediaType);
        using (var document = JsonDocument.Parse(await mapLibreResponse.Content.ReadAsStringAsync()))
        {
            document.RootElement.GetProperty("version").GetInt32().Should().Be(8);
            var layerTypes = document.RootElement.GetProperty("layers")
                .EnumerateArray()
                .Select(l => l.GetProperty("type").GetString())
                .ToArray();
            layerTypes.Should().Contain("circle", "an esriSMS point renderer projects to a MapLibre circle layer");
        }

        // GSR read-back: drawingInfo is back-generated from the stored MapLibre.
        using var esriRequest = new HttpRequestMessage(HttpMethod.Get, path);
        esriRequest.Headers.TryAddWithoutValidation("Accept", GeoServicesDrawingInfoMediaType);
        var esriResponse = await client.SendAsync(esriRequest);
        esriResponse.Be200Ok();
        using (var document = JsonDocument.Parse(await esriResponse.Content.ReadAsStringAsync()))
        {
            var renderer = document.RootElement.GetProperty("renderer");
            renderer.GetProperty("type").GetString().Should().Be("simple");
            var symbol = renderer.GetProperty("symbol");
            symbol.GetProperty("type").GetString().Should().Be("esriSMS");
            var color = symbol.GetProperty("color").EnumerateArray().Select(c => c.GetInt32()).ToArray();
            color.Take(3).Should().Equal(255, 0, 0);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task PutStyle_EsriDrawingInfo_UnboundStyle_Returns400WithoutRebindingToLayerZero()
    {
        const string unboundStyle =
            """
            {
              "version": 8,
              "sources": {
                "layer-0": {
                  "type": "vector",
                  "tiles": ["https://example.test/tiles/{z}/{x}/{y}.mvt"]
                }
              },
              "layers": [
                { "id": "external-points", "type": "circle", "source": "layer-0" }
              ]
            }
            """;
        var client = _fixture.CreateAdminClient();
        var styleId = $"unbound-{Guid.NewGuid():N}";
        using (var content = new StringContent(unboundStyle, Encoding.UTF8, GlStyleMediaType))
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/ogc/styles") { Content = content })
        {
            request.Headers.TryAddWithoutValidation("X-Style-Id", styleId);
            (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.Created);
        }

        using var drawingInfo = new StringContent(
            SimpleRendererDrawingInfoJson,
            Encoding.UTF8,
            GeoServicesDrawingInfoMediaType);
        var response = await client.PutAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}", drawingInfo);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("not bound to a Honua layer");

        var fetched = await client.GetAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}");
        fetched.Be200Ok();
        using var document = JsonDocument.Parse(await fetched.Content.ReadAsStringAsync());
        var sources = document.RootElement.GetProperty("sources");
        sources.TryGetProperty("layer-0", out var externalSource).Should().BeTrue();
        externalSource.GetProperty("tiles")[0].GetString().Should().StartWith("https://example.test/");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task PutStyle_EsriDrawingInfo_MalformedJson_Returns400()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);

        using var content = new StringContent("{ nope", Encoding.UTF8, GeoServicesDrawingInfoMediaType);
        var response = await client.PutAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task PutStyle_EsriDrawingInfo_LossyConversion_NonStrict_Returns204WithWarningHeader()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);

        using var content = new StringContent(NonUniformPictureMarkerDrawingInfoJson, Encoding.UTF8, GeoServicesDrawingInfoMediaType);
        var response = await client.PutAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}", content);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        response.Headers.TryGetValues("X-Style-Unsupported-Symbolizers", out var warnings).Should().BeTrue(
            "a lossy conversion must surface its warnings non-blockingly");
        string.Join(" | ", warnings!).Should().Contain("PICTURE_MARKER_PARTIAL");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task PutStyle_EsriDrawingInfo_LossyConversion_Strict_Returns400WithDiagnostics()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);

        using var content = new StringContent(NonUniformPictureMarkerDrawingInfoJson, Encoding.UTF8, GeoServicesDrawingInfoMediaType);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/ogc/styles/{Uri.EscapeDataString(styleId)}")
        {
            Content = content
        };
        request.Headers.TryAddWithoutValidation("Prefer", "handling=strict");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("PICTURE_MARKER_PARTIAL", "strict rejection must carry the stable diagnostic code");
    }

    // --- Standalone catalog styles (ADR-0048 Phase 2) ---

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/styles")]
    public async Task PostStyle_WithoutStyleIdHeader_AssignsServerGeneratedId()
    {
        var client = _fixture.CreateAdminClient();

        using var content = new StringContent(BuildDefaultStyleJson(), Encoding.UTF8, GlStyleMediaType);
        var response = await client.PostAsync("/ogc/styles", content);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var assignedId = document.RootElement.GetProperty("id").GetString();
        assignedId.Should().StartWith("style-", "the server assigns a stable identifier when none is requested");
        response.Headers.Location!.ToString().Should().Contain(Uri.EscapeDataString(assignedId!));

        var fetched = await client.GetAsync($"/ogc/styles/{Uri.EscapeDataString(assignedId!)}");
        fetched.Be200Ok();
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/styles/{styleId}/metadata")]
    public async Task GetStyleMetadata_StandaloneStyle_ReturnsCatalogMetadata()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await CreateStandaloneStyleAsync(client);

        var response = await client.GetAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}/metadata");

        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("id").GetString().Should().Be(styleId);
        document.RootElement.GetProperty("title").GetString().Should().NotBeNullOrEmpty();
        var links = document.RootElement.GetProperty("links").EnumerateArray().ToArray();
        links.Should().Contain(l => l.GetProperty("rel").GetString() == "stylesheet");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/styles/{styleId}")]
    public async Task GetStylesheet_StandaloneStyle_AcceptSld11_ReturnsDerivedSld()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await CreateStandaloneStyleAsync(client);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/ogc/styles/{Uri.EscapeDataString(styleId)}");
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.ogc.sld+xml;version=1.1");

        var response = await client.SendAsync(request);

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(SldMediaType);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("StyledLayerDescriptor");
        body.Should().Contain("version=\"1.1.0\"");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/styles/{styleId}")]
    public async Task GetStylesheet_StandaloneStyle_AcceptEsriDrawingInfo_ReturnsDrawingInfo()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await CreateStandaloneStyleAsync(client);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/ogc/styles/{Uri.EscapeDataString(styleId)}");
        request.Headers.TryAddWithoutValidation("Accept", GeoServicesDrawingInfoMediaType);

        var response = await client.SendAsync(request);

        response.Be200Ok();
        response.Content.Headers.ContentType?.MediaType.Should().Be(GeoServicesDrawingInfoMediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.TryGetProperty("renderer", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task PutStyle_StandaloneStyle_UpdatesCatalogStyle()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await CreateStandaloneStyleAsync(client);

        using var content = new StringContent(BuildDefaultStyleJson(), Encoding.UTF8, GlStyleMediaType);
        var response = await client.PutAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}", content);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /ogc/styles")]
    [Endpoint("DELETE /ogc/styles/{styleId}")]
    public async Task StylesList_ReflectsCreateAndDelete_ThroughOutputCacheEviction()
    {
        // The styles list is output-cached ("OgcStylesList", tag ogc-styles); successful
        // mutations must evict it so anonymous readers never see a stale list for the TTL.
        var adminClient = _fixture.CreateAdminClient();
        var anonymousClient = _fixture.CreateClient();

        // Prime the anonymous cache entry before the create.
        (await anonymousClient.GetAsync("/ogc/styles")).Be200Ok();

        var styleId = await CreateStandaloneStyleAsync(adminClient);

        var afterCreate = await anonymousClient.GetAsync("/ogc/styles");
        afterCreate.Be200Ok();
        (await ListStyleIdsAsync(afterCreate)).Should().Contain(styleId,
            "creating a style must evict the cached styles list");

        var deleteResponse = await adminClient.DeleteAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var afterDelete = await anonymousClient.GetAsync("/ogc/styles");
        afterDelete.Be200Ok();
        (await ListStyleIdsAsync(afterDelete)).Should().NotContain(styleId,
            "deleting a style must evict the cached styles list");
    }

    // --- Unknown query parameter rejection (OGC common request validation) ---

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/styles")]
    public async Task GetStylesList_UnknownQueryParameter_Returns400()
    {
        var client = _fixture.CreateClient();

        var response = await client.GetAsync("/ogc/styles?bogus=1");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/styles/{styleId}/metadata")]
    public async Task GetStyleMetadata_UnknownQueryParameter_Returns400()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);

        var response = await client.GetAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}/metadata?bogus=1");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /ogc/styles/conformance")]
    [Endpoint("GET /ogc/styles/{styleId}")]
    public async Task GetConformanceAndStylesheet_EnforceQueryParameterAndAcceptValidation()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);

        (await client.GetAsync("/ogc/styles/conformance?bogus=1"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.GetAsync($"/ogc/styles/{Uri.EscapeDataString(styleId)}?bogus=1"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var badAccept = new HttpRequestMessage(HttpMethod.Get, "/ogc/styles/conformance");
        badAccept.Headers.TryAddWithoutValidation("Accept", "image/png");
        (await client.SendAsync(badAccept)).StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    [IntegrationTest]
    [Operation(Operations.Create, Operations.Update)]
    [Endpoint("POST /ogc/styles")]
    [Endpoint("PUT /ogc/styles/{styleId}")]
    public async Task PostAndPutStyle_RequireContentTypeAndEchoPreferenceAppliedOnStrictCollectionPut()
    {
        var client = _fixture.CreateAdminClient();
        var styleId = await SeedAndResolveStyleIdAsync(client);

        using (var postMissingContentType = new HttpRequestMessage(HttpMethod.Post, "/ogc/styles")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(BuildDefaultStyleJson()))
        })
        {
            postMissingContentType.Content.Headers.ContentType = null;
            (await client.SendAsync(postMissingContentType)).StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        }

        using (var putMissingContentType = new HttpRequestMessage(HttpMethod.Put, $"/ogc/styles/{Uri.EscapeDataString(styleId)}")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(BuildDefaultStyleJson()))
        })
        {
            putMissingContentType.Content.Headers.ContentType = null;
            (await client.SendAsync(putMissingContentType)).StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        }

        // Collection-keyed style PUT with Prefer: handling=strict rejects a lenient style omitting sources/source/source-layer
        // and echoes Preference-Applied: handling=strict.
        const string lenientStyle = """{"version":8,"layers":[{"id":"points","type":"circle","paint":{"circle-color":"#ff0000"}}]}""";
        using var strictPut = new HttpRequestMessage(HttpMethod.Put, $"/ogc/styles/{Uri.EscapeDataString(styleId)}")
        {
            Content = new StringContent(lenientStyle, Encoding.UTF8, GlStyleMediaType)
        };
        strictPut.Headers.TryAddWithoutValidation("Prefer", "handling=strict");
        var strictResponse = await client.SendAsync(strictPut);
        strictResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        strictResponse.Headers.TryGetValues("Preference-Applied", out var applied).Should().BeTrue();
        applied.Should().Contain("handling=strict");
    }

    // --- Helpers ---

    private const string SimpleRendererDrawingInfoJson = """
    {
      "renderer": {
        "type": "simple",
        "label": "All features",
        "symbol": {
          "type": "esriSMS",
          "style": "esriSMSCircle",
          "color": [255, 0, 0, 255],
          "size": 8,
          "outline": { "color": [0, 0, 0, 255], "width": 1 }
        }
      }
    }
    """;

    // Two picture markers with divergent offsets/angle: converts, but the layout hints
    // cannot be represented uniformly in MapLibre -> PICTURE_MARKER_PARTIAL warning.
    private const string NonUniformPictureMarkerDrawingInfoJson = """
    {
      "renderer": {
        "type": "uniqueValue",
        "field1": "category",
        "uniqueValueInfos": [
          {
            "value": "A",
            "symbol": {
              "type": "esriPMS",
              "url": "https://example.invalid/icon-a.png",
              "imageData": "QQ==",
              "contentType": "image/png",
              "xoffset": 0,
              "yoffset": 0,
              "angle": 0
            }
          },
          {
            "value": "B",
            "symbol": {
              "type": "esriPMS",
              "url": "https://example.invalid/icon-b.png",
              "imageData": "Qg==",
              "contentType": "image/png",
              "xoffset": 12,
              "yoffset": -4,
              "angle": 45
            }
          }
        ]
      }
    }
    """;

    private static async Task<IReadOnlyList<string>> ListStyleIdsAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("styles")
            .EnumerateArray()
            .Select(s => s.GetProperty("id").GetString()!)
            .ToArray();
    }

    private static async Task<string> CreateStandaloneStyleAsync(HttpClient adminClient)
    {
        var styleId = $"depth-{Guid.NewGuid():N}";
        using var content = new StringContent(BuildDefaultStyleJson(), Encoding.UTF8, GlStyleMediaType);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/ogc/styles") { Content = content };
        request.Headers.TryAddWithoutValidation("X-Style-Id", styleId);

        var response = await adminClient.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return styleId;
    }

    private async Task<string> SeedAndResolveStyleIdAsync(HttpClient adminClient)
    {
        await SeedTestLayerStyleAsync(adminClient);
        return await TestLayerStyle.ListedIdAsync(_fixture, adminClient);
    }

    private static async Task SeedTestLayerStyleAsync(HttpClient adminClient)
    {
        var request = new LayerStyleUpdateRequest
        {
            MapLibreStyle = JsonSerializer.Deserialize<JsonElement>(BuildDefaultStyleJson())
        };

        using var content = JsonContent.Create(request, LayerStyleJsonContext.Default.LayerStyleUpdateRequest);
        using var response = await adminClient.PutAsync(
            $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/style",
            content);
        response.Be200Ok();
    }

    private static string BuildDefaultStyleJson()
    {
        var layer = new StyleLayerDescriptor(
            WebAppFixture.TestLayerId,
            "Test Layer",
            MetadataV2GeometryType.Point);
        var style = StyleDefaults.BuildDefaultMapLibreStyle(layer);
        return JsonSerializer.Serialize(style);
    }
}
