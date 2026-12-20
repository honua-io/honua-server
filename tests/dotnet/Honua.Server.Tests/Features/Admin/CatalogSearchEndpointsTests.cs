// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class CatalogSearchEndpointsTests : IAsyncLifetime
{
    private const string AdminKey = "catalog-search-test-key";
    private readonly TestOperatorAuthorization _authorization = new();
    private readonly IMetadataV2GraphProvider _graphProvider = Substitute.For<IMetadataV2GraphProvider>();
    private readonly WebAppFixture _fixture;
    private HttpClient _adminClient = null!;
    private HttpClient _anonymousClient = null!;

    public CatalogSearchEndpointsTests()
    {
        _graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(CreateSnapshot());
        _fixture = new WebAppFixture();
        _fixture.ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminKey);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<IMetadataV2GraphProvider>();
                services.AddSingleton(_graphProvider);
                services.RemoveAll<IOperatorAuthorizationEvaluator>();
                services.AddSingleton<IOperatorAuthorizationEvaluator>(_authorization);
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _adminClient = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminKey));
        _anonymousClient = _fixture.CreateClient();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    public async Task Search_AnonymousRequest_ReturnsUnauthorized()
    {
        var response = await _anonymousClient.GetAsync("/api/v1/admin/catalog/search?q=parks");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    public async Task Search_OperatorDenied_ReturnsForbidden()
    {
        _authorization.DenyCatalogRead = true;
        try
        {
            var response = await _adminClient.GetAsync("/api/v1/admin/catalog/search?q=parks");
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            _authorization.DenyCatalogRead = false;
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    public async Task Search_AuthorizedQuery_ReturnsGroupedResultsWithNoStoreAndEtag()
    {
        var response = await _adminClient.GetAsync("/api/v1/admin/catalog/search?q=parks");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.ETag!.Tag.Should().Be("\"etag-http\"");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = doc.RootElement.GetProperty("data");
        data.GetProperty("totalCount").GetInt32().Should().Be(2);
        data.GetProperty("folders").GetProperty("items")[0].GetProperty("id").GetString().Should().Be("folder-parks");
        data.GetProperty("styles").GetProperty("items")[0].GetProperty("target").GetString()
            .Should().Be("/ogc/styles/style-parks");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    public async Task Search_InvalidQuery_ReturnsBadRequest()
    {
        var response = await _adminClient.GetAsync("/api/v1/admin/catalog/search?types=invalid");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    public async Task Search_MissingFolder_ReturnsNotFound()
    {
        var response = await _adminClient.GetAsync("/api/v1/admin/catalog/search?folderId=missing");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private sealed class TestOperatorAuthorization : IOperatorAuthorizationEvaluator
    {
        public bool DenyCatalogRead { get; set; }

        public Task<AccessDecision> EvaluateAsync(
            ClaimsPrincipal principal,
            OperatorAuthorizationRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(DenyCatalogRead && request.ResourceType == OperatorResourceType.Catalog
                ? AccessDecision.Forbidden("Catalog read denied.")
                : AccessDecision.Allowed());
    }

    private static MetadataV2GraphSnapshot CreateSnapshot()
    {
        var graph = new MetadataV2Graph
        {
            Folders = [new() { Metadata = new() { Id = "folder-parks", Name = "parks" } }],
            Resources =
            [
                new()
                {
                    Metadata = new() { Id = "style-parks", Name = "parks_style" },
                    Type = MetadataV2ObjectType.Style,
                    Style = new() { Title = "Parks Style", Encodings = [new() { Encoding = "gl-style" }] },
                },
            ],
        };
        return new MetadataV2GraphSnapshot(graph, "\"etag-http\"", DateTimeOffset.UtcNow);
    }
}
