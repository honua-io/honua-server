// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Shared.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Schema;

namespace Honua.Server.Tests.Features.Protocols.Tiles;

[Collection("Database")]
[Protocol(TestProtocols.Mvt)]
public sealed class TileJsonEndpointTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
    }

    private string StylePublicationId => _fixture.GetCurrentV2GraphSnapshot().Graph.Publications
        .First(publication => publication.ResourceId == "res-layer-0" && publication.LayerIndex == WebAppFixture.TestLayerId).Metadata.Id;

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    public async Task GetTileJson_ReturnsTileJsonMetadata()
    {
        var layerId = WebAppFixture.TestLayerId;

        var response = await _fixture.Client.GetAsync($"/tiles/{layerId}/tile.json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(content);

        var root = json.RootElement;
        root.GetProperty("tilejson").GetString().Should().Be("3.0.0");
        root.GetProperty("tiles").GetArrayLength().Should().BeGreaterThan(0);
        root.GetProperty("minzoom").GetInt32().Should().BeGreaterOrEqualTo(0);
        root.GetProperty("maxzoom").GetInt32().Should().BeGreaterOrEqualTo(root.GetProperty("minzoom").GetInt32());
        root.GetProperty("bounds").GetArrayLength().Should().Be(4);
        root.GetProperty("vector_layers").GetArrayLength().Should().BeGreaterThan(0);

        var vectorLayer = root.GetProperty("vector_layers")[0];
        vectorLayer.GetProperty("id").GetString().Should().Be("layer");
        var fields = vectorLayer.GetProperty("fields");
        fields.TryGetProperty("name", out var nameField).Should().BeTrue();
        nameField.GetString().Should().NotBeNullOrWhiteSpace();

        var styleUrl = root.GetProperty("style").GetString();
        styleUrl.Should().NotBeNullOrWhiteSpace();

        var styleResponse = await GetStyleFromTileJsonAsync(styleUrl!);
        styleResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    public async Task GetTileJson_FeatureServerProtocolDisabled_ReturnsNotFound()
    {
        _fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, enabledProtocols: ["Stac"]);

        var response = await _fixture.Client.GetAsync($"/tiles/{WebAppFixture.TestLayerId}/tile.json");

        // /tiles is not a GSR protocol surface, so a real HTTP 404
        // + problem+json body is expected here (AssertGeoServicesErrorAsync tolerates a
        // genuine >=400 status, so this also documents the exact shape below).
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    public async Task GetTileJson_NonExistentLayer_ReturnsRealNotFoundWithProblemJson()
    {
        // An unknown layer must be a real HTTP 404
        // with an RFC 7807 problem+json body, not a 200-wrapped GeoServices error.
        var response = await _fixture.Client.GetAsync("/tiles/999999/tile.json");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");

        var content = await response.Content.ReadAsStringAsync();
        var problem = JsonElement.Parse(content);

        problem.GetProperty("title").GetString().Should().Be("Not Found");
        problem.GetProperty("status").GetInt32().Should().Be(404);
        problem.GetProperty("detail").GetString().Should().Contain("999999");
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    public async Task GetTileJson_ValidatesAgainstSchema()
    {
        var layerId = WebAppFixture.TestLayerId;

        var response = await _fixture.Client.GetAsync($"/tiles/{layerId}/tile.json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();

        // All segments are fixed relative literals, so none can be rooted and
        // silently discard an earlier one.
        var schemaPath = ResolveSchemaPath(Path.Join("tests", "dotnet", "Honua.Server.Tests", "TestData", "tilejson-3.0.schema.json"));
        var schemaJson = await File.ReadAllTextAsync(schemaPath);
        var schema = JSchema.Parse(schemaJson);

        var token = JToken.Parse(content);
        var isValid = token.IsValid(schema, out IList<ValidationError> errors);
        isValid.Should().BeTrue($"TileJSON schema validation failed: {FormatSchemaErrors(errors)}");
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    public async Task GetTileJson_SendsETag_AndAnswersMatchingIfNoneMatchWith304()
    {
        var path = $"/tiles/{WebAppFixture.TestLayerId}/tile.json";

        // The ETag carries the configuration generation, which the host's background poll can advance
        // between two requests. A 200 is accepted only with a new ETag, and revalidation repeats against it.
        for (var attempt = 1; ; attempt++)
        {
            var response = await _fixture.Client.GetAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var etag = response.Headers.ETag;
            etag.Should().NotBeNull("the route is mapped with WithETag and MapLibre revalidates TileJSON");

            using var conditional = new HttpRequestMessage(HttpMethod.Get, path);
            conditional.Headers.IfNoneMatch.Add(etag!);
            var revalidated = await _fixture.Client.SendAsync(conditional);
            if (revalidated.StatusCode == HttpStatusCode.NotModified)
            {
                return;
            }

            revalidated.StatusCode.Should().Be(HttpStatusCode.OK);
            revalidated.Headers.ETag.Should().NotBe(etag, "a matching If-None-Match is answered 304 unless the representation changed");
            attempt.Should().BeLessThan(3, "the configuration generation settles once nothing writes");
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task MapLibre_CanLoadFromTileJson()
    {
        var layerId = WebAppFixture.TestLayerId;

        var tileJsonResponse = await _fixture.Client.GetAsync($"/tiles/{layerId}/tile.json");
        tileJsonResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var tileJsonContent = await tileJsonResponse.Content.ReadAsStringAsync();
        using var tileJsonDoc = JsonDocument.Parse(tileJsonContent);

        var root = tileJsonDoc.RootElement;
        var minZoom = root.TryGetProperty("minzoom", out var minZoomElement) ? minZoomElement.GetInt32() : 0;
        var tileTemplate = root.GetProperty("tiles")[0].GetString();
        tileTemplate.Should().NotBeNullOrWhiteSpace();

        var styleUrl = root.GetProperty("style").GetString();
        styleUrl.Should().NotBeNullOrWhiteSpace();

        var styleResponse = await GetStyleFromTileJsonAsync(styleUrl!);
        styleResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var styleContent = await styleResponse.Content.ReadAsStringAsync();
        using var styleDoc = JsonDocument.Parse(styleContent);

        var styleTileTemplate = TryGetTileTemplateFromStyle(styleDoc.RootElement);
        styleTileTemplate.Should().NotBeNullOrWhiteSpace();

        foreach (var template in new[] { tileTemplate!, styleTileTemplate! })
        {
            template.Should().Contain("{z}").And.Contain("{x}").And.Contain("{y}");
        }

        NormalizeTemplate(tileTemplate!).Should().Be(NormalizeTemplate(styleTileTemplate!));

        var tileUri = BuildTileUri(tileTemplate!, minZoom, 0, 0);
        var tileResponse = await _fixture.Client.GetAsync(tileUri);
        tileResponse.IsSuccessStatusCode.Should().BeTrue();
        if (tileResponse.StatusCode == HttpStatusCode.OK)
        {
            tileResponse.Content.Headers.ContentType?.MediaType.Should().Be("application/vnd.mapbox-vector-tile");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/styles/{publicationId}.json")]
    public async Task GetStyle_ReturnsMapLibreStyle()
    {
        var response = await _fixture.Client.GetAsync($"/api/styles/{Uri.EscapeDataString(StylePublicationId)}.json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(content);

        var root = json.RootElement;
        root.GetProperty("version").GetInt32().Should().Be(8);
        root.GetProperty("sources").ValueKind.Should().Be(JsonValueKind.Object);
        root.GetProperty("layers").GetArrayLength().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    [Endpoint("GET /api/styles/{publicationId}.json")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task GetStyle_OwnedTileSource_AdvertisesTileRouteZoomRange()
    {
        // MapLibre requests every level up to a source's maxzoom, so the served source range must
        // equal the range the /tiles route serves (and TileJSON advertises).
        using var tileJson = JsonDocument.Parse(await _fixture.Client.GetStringAsync($"/tiles/{WebAppFixture.TestLayerId}/tile.json"));
        var minZoom = tileJson.RootElement.GetProperty("minzoom").GetInt32();
        var maxZoom = tileJson.RootElement.GetProperty("maxzoom").GetInt32();
        maxZoom.Should().BeLessThan(22, "the default tile limit is narrower than the stored style's 22");

        using var style = JsonDocument.Parse(await _fixture.Client.GetStringAsync($"/api/styles/{Uri.EscapeDataString(StylePublicationId)}.json"));
        var source = style.RootElement.GetProperty("sources").GetProperty($"layer-{WebAppFixture.TestLayerId}");
        source.GetProperty("maxzoom").GetInt32().Should().Be(maxZoom);
        source.GetProperty("minzoom").GetInt32().Should().Be(minZoom);

        using var beyond = await _fixture.Client.GetAsync($"/tiles/{WebAppFixture.TestLayerId}/{maxZoom + 1}/0/0.mvt");
        beyond.Content.Headers.ContentType?.MediaType.Should().NotBe("application/vnd.mapbox-vector-tile",
            "the route refuses levels above its limit, which is why the style must not advertise them");
        (await beyond.Content.ReadAsStringAsync()).Should().Contain($"Zoom level {maxZoom + 1} is outside supported range",
            "the refusal must be the zoom-range check, not a routing or layer miss");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/styles/{publicationId}.json")]
    public async Task GetStyle_PublicationId_DoesNotAdvertiseStorageAliasDeprecation()
    {
        using var response = await _fixture.Client.GetAsync($"/api/styles/{Uri.EscapeDataString(StylePublicationId)}.json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Contains("Deprecation").Should().BeFalse();
        response.Headers.Contains("Sunset").Should().BeFalse();
    }

    private Task<HttpResponseMessage> GetStyleFromTileJsonAsync(string styleUrl)
    {
        return _fixture.Client.GetAsync(ResolveRequestUri(styleUrl));
    }

    private static string ResolveSchemaPath(string relativePath)
    {
        if (Path.IsPathRooted(relativePath) || File.Exists(relativePath))
        {
            return relativePath;
        }

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        // Second segment is the fixed literal "Honua.sln", so it can never be
        // rooted and silently discard directory.FullName.
        while (directory != null && !File.Exists(Path.Join(directory.FullName, "Honua.sln")))
        {
            directory = directory.Parent;
        }

        if (directory != null)
        {
            // relativePath is guaranteed non-rooted here: the Path.IsPathRooted
            // check above already short-circuited a rooted path.
            var candidate = Path.Join(directory.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return relativePath;
    }

    private static string FormatSchemaErrors(IList<ValidationError> errors)
    {
        if (errors.Count == 0)
        {
            return "no errors reported";
        }

        var builder = new StringBuilder();
        foreach (var error in errors)
        {
            if (builder.Length > 0)
            {
                builder.Append(" | ");
            }
            builder.Append(error.Message);
        }

        return builder.ToString();
    }

    private static string? TryGetTileTemplateFromStyle(JsonElement root)
    {
        if (!root.TryGetProperty("sources", out var sources) || sources.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var sourceDefinition in sources.EnumerateObject().Select(source => source.Value))
        {
            if (!sourceDefinition.TryGetProperty("type", out var typeElement))
            {
                continue;
            }

            if (!string.Equals(typeElement.GetString(), "vector", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (sourceDefinition.TryGetProperty("tiles", out var tiles) && tiles.ValueKind == JsonValueKind.Array && tiles.GetArrayLength() > 0)
            {
                return tiles[0].GetString();
            }
        }

        return null;
    }

    private Uri BuildTileUri(string template, int z, int x, int y)
    {
        var url = template
            .Replace("{z}", z.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{x}", x.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("{y}", y.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);

        return ResolveRequestUri(url);
    }

    private string NormalizeTemplate(string template) => ResolveRequestUri(template).PathAndQuery;

    private Uri ResolveRequestUri(string url)
    {
        // Root-relative paths can be interpreted as file URIs on Windows.
        // Resolve both forms against the HTTP fixture before comparing paths.
        var baseAddress = _fixture.Client.BaseAddress ?? new Uri("http://localhost");
        return new Uri(baseAddress, url);
    }
}
