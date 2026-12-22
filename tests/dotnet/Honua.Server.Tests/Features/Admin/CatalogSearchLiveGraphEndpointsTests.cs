// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Styling;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class CatalogSearchLiveGraphEndpointsTests : IAsyncLifetime
{
    private const string AdminKey = "catalog-search-live-key";

    private const string SearchRoute = "/api/v1/admin/catalog/search";

    private const string SeededServiceName = WebAppFixture.TestServiceId;

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;
    private string _etag = string.Empty;

    public CatalogSearchLiveGraphEndpointsTests()
    {
        _fixture = new WebAppFixture();
        _fixture.ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminKey);
        }).ConfigureServices(services => FolderPostgresTestHost.Configure(services, () => _fixture.CurrentSchema));
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await FolderPostgresTestHost.InstallSchemaAsync(_fixture);
        _client = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminKey));
        var folders = await _client.GetAsync("/api/v1/admin/folders");
        folders.StatusCode.Should().Be(HttpStatusCode.OK);
        _etag = folders.Headers.ETag!.ToString();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    [Endpoint("POST /api/v1/admin/folders")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/folder")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/style")]
    public async Task SearchCatalog_FolderScopeOverPersistedGraph_ReturnsAllFourGroups()
    {
        var folderId = await CreateFolderAsync("CatalogParks");
        await SendWithEtagAsync(HttpMethod.Put, $"/api/v1/admin/services/{SeededServiceName}/folder", new { folderId });
        await PutLayerStyleAsync();

        var response = await _client.GetAsync($"{SearchRoute}?folderId={folderId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.ETag.Should().NotBeNull();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = document.RootElement.GetProperty("data");
        Items(data, "folders").Should().ContainSingle(item => item.GetProperty("id").GetString() == folderId);
        Items(data, "services").Should().ContainSingle(item =>
            item.GetProperty("name").GetString() == SeededServiceName
            && item.GetProperty("folderId").GetString() == folderId);
        Items(data, "layers").Should().Contain(item =>
            item.GetProperty("serviceName").GetString() == SeededServiceName
            && item.GetProperty("target").GetString()!.StartsWith($"/admin/services/{SeededServiceName}", StringComparison.Ordinal));
        Items(data, "styles").Should().NotBeEmpty()
            .And.OnlyContain(item => item.GetProperty("target").GetString()!.StartsWith("/ogc/styles/", StringComparison.Ordinal));
        data.GetProperty("totalCount").GetInt32().Should().Be(
            new[] { "folders", "services", "layers", "styles" }.Sum(group => Total(data, group)));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    [Endpoint("POST /api/v1/admin/folders")]
    public async Task SearchCatalog_CursorContinuation_ReturnsNextPageWithoutOverlap()
    {
        foreach (var name in new[] { "PagedAlpha", "PagedBravo", "PagedCharlie" })
        {
            await CreateFolderAsync(name);
        }

        using var first = await SearchDataAsync("q=Paged&types=folders&limit=2");
        var firstIds = Items(first.RootElement.GetProperty("data"), "folders").Select(Id).ToArray();
        var cursor = NextCursor(first.RootElement.GetProperty("data"));
        cursor.Should().NotBeNullOrEmpty();
        using var second = await SearchDataAsync($"q=Paged&types=folders&limit=2&cursor={Uri.EscapeDataString(cursor!)}");
        var secondData = second.RootElement.GetProperty("data");
        var secondIds = Items(secondData, "folders").Select(Id).ToArray();

        firstIds.Should().HaveCount(2);
        Total(first.RootElement.GetProperty("data"), "folders").Should().Be(3);
        secondIds.Should().ContainSingle().And.NotIntersectWith(firstIds);
        NextCursor(secondData).Should().BeNull();
        Items(secondData, "folders").Select(item => item.GetProperty("name").GetString())
            .Should().Equal("PagedCharlie");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    [Endpoint("POST /api/v1/admin/folders")]
    [Endpoint("DELETE /api/v1/admin/folders/{id}")]
    public async Task SearchCatalog_DeletedFolderAndNoMatches_ReturnsEmptyGroupsAndRejectsItsScope()
    {
        var deletedId = await CreateFolderAsync("RetiredDrainage");
        await SendWithEtagAsync(HttpMethod.Delete, $"/api/v1/admin/folders/{deletedId}", body: null);

        using var deleted = await SearchDataAsync("q=RetiredDrainage");
        using var empty = await SearchDataAsync("q=no-such-catalog-entry");

        foreach (var data in new[] { deleted.RootElement.GetProperty("data"), empty.RootElement.GetProperty("data") })
        {
            data.GetProperty("totalCount").GetInt32().Should().Be(0);
            NextCursor(data).Should().BeNull();
            new[] { "folders", "services", "layers", "styles" }
                .Should().OnlyContain(group => Total(data, group) == 0 && Items(data, group).Length == 0);
        }

        (await _client.GetAsync($"{SearchRoute}?folderId={deletedId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTheory]
    [InlineData("types=reports")]
    [InlineData("environment=not%20valid!")]
    [InlineData("limit=0")]
    [InlineData("cursor=not-a-cursor")]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    public async Task SearchCatalog_InvalidScopeParameter_ReturnsBadRequest(string query)
    {
        var response = await _client.GetAsync($"{SearchRoute}?{query}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/services")]
    public async Task ListServices_WithNameQuery_KeepsServiceNameFilterBehaviour()
    {
        using var matching = JsonDocument.Parse(await _client.GetStringAsync($"/api/v1/admin/services?q={SeededServiceName}"));
        using var unmatched = JsonDocument.Parse(await _client.GetStringAsync("/api/v1/admin/services?q=no-such-service-name"));

        matching.RootElement.GetProperty("data").GetProperty("items").EnumerateArray()
            .Should().Contain(item => item.GetProperty("serviceName").GetString() == SeededServiceName);
        unmatched.RootElement.GetProperty("data").GetProperty("total").GetInt32().Should().Be(0);
        unmatched.RootElement.GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(0);
    }

    private async Task<string> CreateFolderAsync(string name)
    {
        var created = await SendWithEtagAsync(HttpMethod.Post, "/api/v1/admin/folders", new { name });
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("data").GetProperty("metadata").GetProperty("id").GetString()!;
    }

    private async Task<HttpResponseMessage> SendWithEtagAsync(HttpMethod method, string uri, object? body)
    {
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("If-Match", _etag);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        var response = await _client.SendAsync(request);
        response.IsSuccessStatusCode.Should().BeTrue($"{method} {uri} failed: {await response.Content.ReadAsStringAsync()}");
        _etag = response.Headers.ETag?.ToString() ?? _etag;
        return response;
    }

    private async Task PutLayerStyleAsync()
    {
        var layer = new StyleLayerDescriptor(WebAppFixture.TestLayerId, "Test Layer", MetadataV2GeometryType.Point);
        var request = new LayerStyleUpdateRequest
        {
            MapLibreStyle = JsonSerializer.SerializeToElement(StyleDefaults.BuildDefaultMapLibreStyle(layer))
        };
        using var content = JsonContent.Create(request, LayerStyleJsonContext.Default.LayerStyleUpdateRequest);
        using var response = await _client.PutAsync(
            $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/style", content);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private async Task<JsonDocument> SearchDataAsync(string query)
    {
        var response = await _client.GetAsync($"{SearchRoute}?{query}");
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        return JsonDocument.Parse(text);
    }

    private static JsonElement[] Items(JsonElement data, string group)
        => data.GetProperty(group).GetProperty("items").EnumerateArray().ToArray();

    private static int Total(JsonElement data, string group) => data.GetProperty(group).GetProperty("total").GetInt32();

    private static string? NextCursor(JsonElement data)
        => data.TryGetProperty("nextCursor", out var cursor) ? cursor.GetString() : null;

    private static string? Id(JsonElement item) => item.GetProperty("id").GetString();
}
