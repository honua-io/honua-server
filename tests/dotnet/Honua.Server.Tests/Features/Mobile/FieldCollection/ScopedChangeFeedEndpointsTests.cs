// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Mobile.FieldCollection;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Features)]
public sealed class ScopedChangeFeedEndpointsTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro);
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.Client;
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public async Task GetChangeFeed_ValidRequest_ReturnsOkWithNoStore()
    {
        var response = await _client.GetAsync($"/api/v1/fieldcollection/layers/{WebAppFixture.TestLayerId}/change-feed");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("status").GetString().Should().Be("Ok");
        json.RootElement.GetProperty("entries").ValueKind.Should().Be(JsonValueKind.Array);
        json.RootElement.GetProperty("nextCursor").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public async Task GetChangeFeed_MalformedCursor_ReturnsBadRequest()
    {
        var response = await _client.GetAsync($"/api/v1/fieldcollection/layers/{WebAppFixture.TestLayerId}/change-feed?cursor=garbage");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public async Task GetChangeFeed_MalformedBbox_ReturnsBadRequest()
    {
        var response = await _client.GetAsync($"/api/v1/fieldcollection/layers/{WebAppFixture.TestLayerId}/change-feed?bbox=10,20,5,30");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public async Task GetChangeFeed_WithoutProEntitlement_ReturnsPaymentRequired()
    {
        var community = new WebAppFixture().WithTestLicense(HonuaEdition.Community);
        await community.InitializeAsync();
        try
        {
            var response = await community.Client.GetAsync($"/api/v1/fieldcollection/layers/{WebAppFixture.TestLayerId}/change-feed");
            response.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        }
        finally
        {
            await community.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/fieldcollection/layers/{layerId}/change-feed")]
    public async Task GetChangeFeed_RlsDeniedLayer_ReturnsForbidden()
    {
        var denied = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureServices(services =>
                services.AddSingleton<IRowLevelSecurityFilterSource>(new AlwaysDenyRlsSource()));
        await denied.InitializeAsync();
        try
        {
            var response = await denied.Client.GetAsync("/api/v1/fieldcollection/layers/999999/change-feed");
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            await denied.DisposeAsync();
        }
    }

    private sealed class AlwaysDenyRlsSource : IRowLevelSecurityFilterSource
    {
        public bool IsCallerRead => true;

        public Task<SqlFragment?> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
            => Task.FromResult<SqlFragment?>(null);
    }
}
