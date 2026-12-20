// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class AdminLayerStatusTests
    : IClassFixture<AdminLayerStatusTests.SeededHost>, IAsyncLifetime
{
    private const string Route = "/api/v1/admin/metadata/layers/0/status";
    private const string ValidBody = """{"lifecycle":"draft"}""";

    private readonly SeededHost _host;
    private readonly WebAppFixture _fixture;

    public AdminLayerStatusTests(SeededHost host)
    {
        _host = host;
        _fixture = host.Application;
    }

    public Task InitializeAsync() => _host.RestoreSeededStateAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public sealed class SeededHost() : SeededMetadataHost(new WebAppFixture()
        .ConfigureWebHost(builder => builder.UseEnvironment("Test")
            .UseSetting("HONUA_DEV_AUTH", "false")
            .UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword)));

    [IntegrationTheory]
    [InlineData("active", true)]
    [InlineData("deprecated", true)]
    [InlineData("draft", false)]
    [InlineData("retired", false)]
    [InlineData("archived", false)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}")]
    [Endpoint("GET /odata/Layers({layerId})")]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    public async Task Lifecycle_Set_RoundTripsAndDecidesWhetherEveryProtocolServesTheLayer(string lifecycle, bool served)
    {
        using var client = _fixture.CreateAdminClient();

        using var response = await PutAsync(client, $$"""{"lifecycle":"{{lifecycle}}"}""");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await ReadAsync(client);
        saved.GetProperty("storageLayerId").GetInt32().Should().Be(0);
        saved.GetProperty("lifecycle").GetString().Should().Be(lifecycle);
        foreach (var path in ServedLayerPaths)
        {
            (await IsServedAsync(client, path)).Should().Be(served, path);
        }
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    public async Task Lifecycle_DraftThenActive_ServesTheLayerAgain()
    {
        using var client = _fixture.CreateAdminClient();
        using var draft = await PutAsync(client, ValidBody);
        (await IsServedAsync(client, ServedLayerPaths[0])).Should().BeFalse();

        using var active = await PutAsync(client, """{"lifecycle":"active"}""");

        active.StatusCode.Should().Be(HttpStatusCode.OK);
        (await IsServedAsync(client, ServedLayerPaths[0])).Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("GET /api/v1/console/content/{id}")]
    public async Task State_SetAlone_ShowsInConsoleContentAndKeepsTheLayerServed()
    {
        using var client = _fixture.CreateAdminClient();

        using var response = await PutAsync(client, """{"state":"degraded"}""");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await ReadAsync(client);
        saved.GetProperty("state").GetString().Should().Be("degraded");
        saved.GetProperty("lifecycle").GetString().Should().Be("active");
        (await IsServedAsync(client, ServedLayerPaths[0])).Should().BeTrue();
        var publication = _fixture.GetCurrentV2GraphSnapshot().PublicationsForStorageLayer(0).First();
        using var content = await client.GetAsync($"/api/v1/console/content/{Uri.EscapeDataString(publication.Metadata.Id)}");
        content.StatusCode.Should().Be(HttpStatusCode.OK);
        (await content.Content.ReadAsStringAsync()).Should().Contain("\"operationalState\":\"degraded\"");
    }

    [IntegrationTheory]
    [InlineData("{}")]
    [InlineData("""{"lifecycle":"unknown"}""")]
    [InlineData("""{"lifecycle":"published"}""")]
    [InlineData("""{"lifecycle":"draft","state":"broken"}""")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    public async Task Update_InvalidStatus_Returns400AndStoresNothing(string body)
    {
        using var client = _fixture.CreateAdminClient();
        var before = _fixture.GetCurrentV2GraphSnapshot().Etag;

        using var response = await PutAsync(client, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _fixture.GetCurrentV2GraphSnapshot().Etag.Should().Be(before);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    public async Task Route_AnonymousOrReader_IsRefused()
    {
        using var anonymous = _fixture.CreateClient();
        using var reader = await CreateReaderClientAsync();

        using var anonymousRead = await anonymous.GetAsync(Route);
        using var anonymousWrite = await PutAsync(anonymous, ValidBody);
        using var readerRead = await reader.GetAsync(Route);
        using var readerWrite = await PutAsync(reader, ValidBody);

        anonymousRead.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        anonymousWrite.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        readerRead.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        readerWrite.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    public async Task Route_UnpublishedLayer_ReturnsNotFound()
    {
        const string missing = "/api/v1/admin/metadata/layers/999999/status";
        using var client = _fixture.CreateAdminClient();
        using var content = new StringContent(ValidBody, Encoding.UTF8, "application/json");

        using var read = await client.GetAsync(missing);
        using var write = await client.PutAsync(missing, content);

        read.StatusCode.Should().Be(HttpStatusCode.NotFound);
        write.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static readonly string[] ServedLayerPaths =
    [
        "/rest/services/test/FeatureServer/0?f=json",
        "/ogc/features/collections/0",
        "/odata/Layers(0)",
        "/tiles/0/tile.json",
    ];

    // GeoServices reports a missing layer as an error object in a 200 response.
    private static async Task<bool> IsServedAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (response.StatusCode == HttpStatusCode.OK && !document.RootElement.TryGetProperty("error", out _))
        {
            return true;
        }

        var missing = response.StatusCode == HttpStatusCode.NotFound
            || document.RootElement.GetProperty("error").GetProperty("code").GetInt32() == 404;
        missing.Should().BeTrue($"{path} answered {response.StatusCode}");
        return false;
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client)
    {
        using var response = await client.GetAsync(Route);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("data").Clone();
    }

    private static async Task<HttpResponseMessage> PutAsync(HttpClient client, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await client.PutAsync(Route, content);
    }

    private async Task<HttpClient> CreateReaderClientAsync()
    {
        var key = await _fixture.GetService<IAdminApiKeyStore>().CreateAsync(
            $"metadata-reader-{Guid.NewGuid():N}", ["studio:enduser"], null, null, default);
        return _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", key.Key));
    }
}
