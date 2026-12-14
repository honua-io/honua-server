// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Console.Domain;
using Honua.Server.Features.Console.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Console;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Update)]
public sealed class ConsoleContentConcurrencyTests : IAsyncLifetime
{
    private const string AdminPassword = "console-admin-key";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public ConsoleContentConcurrencyTests()
    {
        _fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .UseProcessLocalConsoleState();
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/content")]
    [Endpoint("GET /api/v1/console/content/{id}")]
    [Endpoint("PATCH /api/v1/console/content/{id}")]
    public async Task Patch_WithStaleIfMatch_Returns412AndKeepsTheOtherWrite()
    {
        var (id, createdTag) = await CreateMapAsync("etag-patch-map");
        var read = await _client.GetAsync($"/api/v1/console/content/{id}");
        read.Headers.ETag!.Tag.Should().Be(createdTag);

        var first = await PatchAsync(id, "First editor", createdTag);
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        var firstTag = first.Headers.ETag!.Tag;
        firstTag.Should().NotBe(createdTag);

        var stale = await PatchAsync(id, "Second editor", createdTag);
        await AssertPreconditionFailedAsync(stale);

        var retried = await PatchAsync(id, "Second editor", firstTag);
        retried.StatusCode.Should().Be(HttpStatusCode.OK, await retried.Content.ReadAsStringAsync());
        (await TitleAsync(id)).Should().Be("Second editor");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/content")]
    [Endpoint("PUT /api/v1/console/content/{id}")]
    [Endpoint("PATCH /api/v1/console/content/{id}")]
    public async Task Put_WithStaleIfMatch_Returns412_AndWithoutIfMatchTheLastWriterWins()
    {
        var (id, createdTag) = await CreateMapAsync("etag-put-map");
        (await PatchAsync(id, "Patched", ifMatch: null)).StatusCode.Should().Be(HttpStatusCode.OK);

        using var stalePut = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/console/content/{id}")
        {
            Content = JsonContent.Create(Replacement("Replaced"), options: JsonOptions)
        };
        stalePut.Headers.TryAddWithoutValidation("If-Match", createdTag);
        await AssertPreconditionFailedAsync(await _client.SendAsync(stalePut));

        var unconditional = await _client.PutAsJsonAsync($"/api/v1/console/content/{id}", Replacement("Replaced"), JsonOptions);
        unconditional.StatusCode.Should().Be(HttpStatusCode.OK, await unconditional.Content.ReadAsStringAsync());
        unconditional.Headers.ETag.Should().NotBeNull();
        (await TitleAsync(id)).Should().Be("Replaced");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/content")]
    [Endpoint("DELETE /api/v1/console/content/{id}")]
    public async Task Delete_WithStaleIfMatch_Returns412AndKeepsTheItem()
    {
        var (id, createdTag) = await CreateMapAsync("etag-delete-map");
        var patched = await PatchAsync(id, "Changed", ifMatch: null);
        patched.StatusCode.Should().Be(HttpStatusCode.OK);

        using var staleDelete = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/console/content/{id}");
        staleDelete.Headers.TryAddWithoutValidation("If-Match", createdTag);
        await AssertPreconditionFailedAsync(await _client.SendAsync(staleDelete));
        (await TitleAsync(id)).Should().Be("Changed");

        using var currentDelete = new HttpRequestMessage(HttpMethod.Delete, $"/api/v1/console/content/{id}");
        currentDelete.Headers.TryAddWithoutValidation("If-Match", patched.Headers.ETag!.Tag);
        (await _client.SendAsync(currentDelete)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<(string Id, string ETag)> CreateMapAsync(string name)
    {
        var request = new CreateConsoleContentItemRequest
        {
            Name = name,
            ItemType = ConsoleContentItemType.Map,
            Title = "Original",
            Visibility = ConsoleVisibility.Organization,
        };
        var response = await _client.PostAsJsonAsync("/api/v1/console/content", request, JsonOptions);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, text);
        response.Headers.ETag.Should().NotBeNull();
        var id = JsonElement.Parse(text).GetProperty("data").GetProperty("id").GetString()!;
        return (id, response.Headers.ETag!.Tag);
    }

    private static UpdateConsoleContentItemRequest Replacement(string title) => new()
    {
        Name = "etag-put-map",
        ItemType = ConsoleContentItemType.Map,
        Title = title,
        Visibility = ConsoleVisibility.Organization,
    };

    private async Task<HttpResponseMessage> PatchAsync(string id, string title, string? ifMatch)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/console/content/{id}")
        {
            Content = JsonContent.Create(new PatchConsoleContentItemRequest { Title = title }, options: JsonOptions)
        };
        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await _client.SendAsync(request);
    }

    private async Task<string?> TitleAsync(string id)
    {
        var text = await _client.GetStringAsync($"/api/v1/console/content/{id}");
        return JsonElement.Parse(text).GetProperty("data").GetProperty("title").GetString();
    }

    private static async Task AssertPreconditionFailedAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed, text);
        JsonElement.Parse(text).GetProperty("detail").GetString().Should().Contain("changed after it was read");
    }
}
