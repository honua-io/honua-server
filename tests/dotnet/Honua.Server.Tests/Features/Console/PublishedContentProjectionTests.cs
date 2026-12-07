// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Console.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Console.Models;
using Honua.Server.Features.Console.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Console;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.GetMetadata)]
public sealed partial class PublishedContentProjectionTests : IAsyncLifetime
{
    private const string AdminKey = "published-content-test-key";
    private readonly TestMetadataV2GraphProvider _provider = new(Graph());
    private readonly WebAppFixture _fixture;
    private HttpClient _admin = null!;
    // A read-only admin key is not a full administrator, so graph role lists still decide what it sees.
    private HttpClient _reader = null!;

    public PublishedContentProjectionTests()
    {
        _fixture = new WebAppFixture()
            .ReplaceService<IMetadataV2GraphProvider>(_provider)
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminKey);
            })
            .UseProcessLocalConsoleState();
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _admin = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminKey));
        var readKey = await _fixture.Services.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
            "published-content-reader", ["admin:read"], DateTimeOffset.UtcNow.AddHours(1), "published-content-test",
            CancellationToken.None);
        _reader = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", readKey.Key));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/content")]
    [Endpoint("GET /api/v1/console/content/{id}")]
    public async Task GetContent_GraphLifecycle_TracksPublishRepublishDisableAndDelete()
    {
        using var first = await ReadContentAsync("?itemType=layer");
        var layer = Assert.Single(first.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("publication", layer.GetProperty("id").GetString());
        Assert.Equal("Parcels", layer.GetProperty("title").GetString());
        Assert.EndsWith("/rest/services/Survey/Parcels/FeatureServer/0",
            layer.GetProperty("typeMetadata").GetProperty("url").GetString());

        var graph = Graph();
        _provider.SetGraph(graph with
        {
            Resources = [graph.Resources[0] with { Metadata = graph.Resources[0].Metadata with { Title = "Revised parcels" } }]
        });
        using var detailResponse = await _admin.GetAsync("/api/v1/console/content/publication");
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        using var detail = JsonDocument.Parse(await detailResponse.Content.ReadAsStringAsync());
        Assert.Equal("Revised parcels", detail.RootElement.GetProperty("data").GetProperty("title").GetString());

        _provider.SetGraph(graph with
        {
            Publications = [graph.Publications[0] with { Status = new() { Lifecycle = MetadataV2LifecycleStatus.Retired } }]
        });
        using var disabled = await ReadContentAsync();
        Assert.Empty(disabled.RootElement.GetProperty("items").EnumerateArray());
        using var absent = await _admin.GetAsync("/api/v1/console/content/publication");
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);

        _provider.SetGraph(graph with { Services = [], Resources = [], Publications = [] });
        using var deleted = await ReadContentAsync();
        Assert.Equal(0, deleted.RootElement.GetProperty("total").GetInt32());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/content")]
    [Endpoint("GET /api/v1/console/content/search")]
    public async Task GetContent_RestrictedResource_ExcludesLayerAndServiceFromTotalsAndSearch()
    {
        var graph = Graph();
        _provider.SetGraph(graph with
        {
            Resources = [graph.Resources[0] with { AccessPolicy = new() { AllowedRoles = ["survey-reader"] } }]
        });
        using var listed = await ReadContentAsync(reader: _reader);
        Assert.Equal(0, listed.RootElement.GetProperty("total").GetInt32());
        using var searched = await ReadContentAsync("/search?q=Parcels", reader: _reader);
        Assert.Equal(0, searched.RootElement.GetProperty("total").GetInt32());
        using var adminListed = await ReadContentAsync();
        Assert.Equal(3, adminListed.RootElement.GetProperty("total").GetInt32());
    }

    [IntegrationTheory]
    [InlineData("anonymous", 1)]
    [InlineData("other-role", 2)]
    [InlineData("admin-role", 3)]
    [Endpoint("GET /sharing/rest/search")]
    public async Task SearchPortal_CallerAccess_FiltersBeforeCounting(string caller, int expectedCount)
    {
        var graph = Graph();
        var policies = new AccessPolicy[]
        {
            new() { AllowAnonymous = true },
            new(),
            new() { AllowedRoles = [caller == "admin-role" ? "admin" : "survey-reader"] }
        };
        _provider.SetGraph(graph with
        {
            Services = policies.Select((policy, index) => graph.Services[0] with
            {
                Metadata = graph.Services[0].Metadata with { Id = "service-" + index, Name = "parcels-" + index },
                PublicName = "Parcels-" + index,
                AccessPolicy = policy
            }).ToArray(),
            Publications = policies.Select((_, index) => graph.Publications[0] with
            {
                Metadata = graph.Publications[0].Metadata with { Id = "publication-" + index },
                ServiceId = "service-" + index
            }).ToArray()
        });
        using var anonymous = _fixture.CreateClient();
        using var namedUser = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("Referer", "https://portal.test"));
        var (client, path) = caller switch
        {
            "anonymous" => (anonymous, "/sharing/rest/search?f=json"),
            "other-role" => (namedUser, $"/sharing/rest/search?f=json&token={Uri.EscapeDataString(await IssueNamedUserTokenAsync())}"),
            _ => (_admin, "/sharing/rest/search?f=json")
        };
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(expectedCount, payload.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(expectedCount, payload.RootElement.GetProperty("results").GetArrayLength());
    }

    [IntegrationTheory]
    [InlineData("service")]
    [InlineData("publication")]
    [InlineData("resource")]
    [Operation(Operations.TestInfrastructure)]
    public async Task CreateContent_WithAPublishedId_IsRefusedAsAClientError(string publishedId)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ProjectedConsoleContentStore>();

        var refusal = await Assert.ThrowsAsync<ConsoleContentIdConflictException>(() => store.CreateAsync(new ConsoleContentItem
        {
            Id = publishedId,
            Name = "collision",
            ItemType = ConsoleContentItemType.Layer,
        }));

        Assert.Equal("Published metadata is read-only in the content catalog.", refusal.Message);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/content")]
    [Endpoint("GET /api/v1/console/content/{id}")]
    [Endpoint("PATCH /api/v1/console/content/{id}")]
    public async Task GetContent_StoredIdentityCollision_PreservesGraphAuthorizationAndOwnership()
    {
        var store = _fixture.Services.GetRequiredService<IAuthoredConsoleContent>();
        await store.CreateAsync(new()
        {
            Id = "publication",
            Name = "collision",
            Title = "Stored collision",
            ItemType = ConsoleContentItemType.Layer,
            Visibility = ConsoleVisibility.Public
        });
        using var initial = await ReadContentAsync("?itemType=layer");
        Assert.Equal("Parcels", Assert.Single(initial.RootElement.GetProperty("items").EnumerateArray()).GetProperty("title").GetString());
        var graph = Graph();
        _provider.SetGraph(graph with
        {
            Resources = [graph.Resources[0] with { AccessPolicy = new() { AllowedRoles = ["survey-reader"] } }]
        });
        using var denied = await ReadContentAsync(reader: _reader);
        Assert.Equal(0, denied.RootElement.GetProperty("total").GetInt32());
        using var detail = await _reader.GetAsync("/api/v1/console/content/publication");
        Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
        using var patch = new StringContent("{\"title\":\"Changed\"}", System.Text.Encoding.UTF8, "application/json");
        using var patched = await _admin.PatchAsync("/api/v1/console/content/publication", patch);
        Assert.Equal(HttpStatusCode.NotFound, patched.StatusCode);
        Assert.Equal("Stored collision", (await store.GetAsync("publication"))!.Title);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/content")]
    public async Task GetContent_MultipleAuthoredPages_PaginatesAfterCombiningWithGraphItems()
    {
        var store = _fixture.Services.GetRequiredService<IAuthoredConsoleContent>();
        for (var index = 0; index < 201; index++)
        {
            await store.CreateAsync(new()
            {
                Id = $"authored-{index:D3}",
                Name = $"authored-{index:D3}",
                ItemType = ConsoleContentItemType.Map
            });
        }
        using var first = await ReadContentAsync("?limit=200");
        Assert.Equal(204, first.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(200, first.RootElement.GetProperty("items").GetArrayLength());
        var cursor = first.RootElement.GetProperty("nextCursor").GetString();
        Assert.False(string.IsNullOrWhiteSpace(cursor));
        using var next = await ReadContentAsync("?limit=200&cursor=" + Uri.EscapeDataString(cursor!));
        Assert.Equal(204, next.RootElement.GetProperty("total").GetInt32());
        var remainder = next.RootElement.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()!).ToArray();
        Assert.Equal(["authored-200", "publication", "resource", "service"], remainder);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/open-data/datasets/{id}")]
    [Endpoint("GET /api/v1/open-data/datasets/{id}/data.json")]
    [Endpoint("GET /api/v1/open-data/datasets/{id}/schema.org")]
    [Endpoint("PUT /api/v1/console/content/{id}/share/access")]
    [Endpoint("PUT /api/v1/console/content/{id}/open-data")]
    public async Task GetContent_GraphItems_DoNotOptIntoAuthoredSharingOrOpenData()
    {
        using var anonymous = _fixture.CreateClient();
        foreach (var suffix in new[] { "", "/data.json", "/schema.org" })
        {
            using var response = await anonymous.GetAsync("/api/v1/open-data/datasets/service" + suffix);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using var shared = await _admin.PutAsJsonAsync("/api/v1/console/content/service/share/access",
            new UpdateShareAccessRequest { AccessTier = ConsoleShareAccessTier.PublicIndexed });
        Assert.Equal(HttpStatusCode.NotFound, shared.StatusCode);
        using var saved = await _admin.PutAsJsonAsync("/api/v1/console/content/service/open-data", new UpdateOpenDataPageRequest { Title = "Catalog" });
        Assert.Equal(HttpStatusCode.NotFound, saved.StatusCode);
    }

    [IntegrationTheory]
    [InlineData("publication")]
    [InlineData("service")]
    [InlineData("cross-kind")]
    [Endpoint("GET /api/v1/console/content")]
    public async Task GetContent_DuplicateGraphIdentities_UsesFirstItemWithoutFailing(string collision)
    {
        var graph = Graph();
        _provider.SetGraph(collision switch
        {
            "publication" => graph with { Publications = [graph.Publications[0], graph.Publications[0] with { TitleOverride = "Duplicate" }] },
            "service" => graph with { Services = [graph.Services[0], graph.Services[0] with { Metadata = graph.Services[0].Metadata with { Title = "Duplicate" } }] },
            _ => graph with { Publications = [graph.Publications[0] with { Metadata = graph.Publications[0].Metadata with { Id = "service" } }] }
        });
        using var listed = await ReadContentAsync();
        var items = listed.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(collision == "cross-kind" ? 2 : 3, items.Length);
        Assert.DoesNotContain(items, item => item.GetProperty("title").GetString() == "Duplicate");
        var service = Assert.Single(items, item => item.GetProperty("itemType").GetString() == "service");
        Assert.True(service.GetProperty("typeMetadata").TryGetProperty("serviceType", out _));
        Assert.Equal("/rest/services/Survey/Parcels/FeatureServer", service.GetProperty("typeMetadata").GetProperty("routeBase").GetString());
        Assert.True(service.GetProperty("typeMetadata").TryGetProperty("publications", out _));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/content")]
    [Endpoint("GET /api/v1/console/content/{id}")]
    public async Task GetContent_MixedResourceAccess_CountsOnlyReadableLayers()
    {
        var graph = Graph();
        _provider.SetGraph(graph with
        {
            Resources = [graph.Resources[0], graph.Resources[0] with
            {
                Metadata = graph.Resources[0].Metadata with { Id = "restricted", Name = "restricted", Title = "Restricted" },
                AccessPolicy = new() { AllowedRoles = ["survey-reader"] }
            }],
            Publications = [graph.Publications[0], graph.Publications[0] with
            {
                Metadata = graph.Publications[0].Metadata with { Id = "restricted-publication" },
                ResourceId = "restricted", LayerIndex = 1
            }]
        });
        var scopedKey = await _fixture.Services.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
            $"published-content-mixed-{Guid.NewGuid():N}", ["admin:read", "read:internal/parcels"],
            DateTimeOffset.UtcNow.AddHours(1), "published-content-test", CancellationToken.None);
        using var scopedReader = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", scopedKey.Key));
        using var listed = await ReadContentAsync(reader: scopedReader);
        Assert.Equal(3, listed.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(["publication", "resource", "service"], listed.RootElement.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()));
        using var denied = await scopedReader.GetAsync("/api/v1/console/content/restricted-publication");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using var adminListed = await ReadContentAsync();
        Assert.Equal(5, adminListed.RootElement.GetProperty("total").GetInt32());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/content")]
    public async Task GetContent_ResourceWithMultipleProtocols_ListsItsPrimaryPublicationOnce()
    {
        var graph = Graph();
        _provider.SetGraph(graph with
        {
            Publications = [graph.Publications[0], graph.Publications[0] with
            {
                Metadata = graph.Publications[0].Metadata with { Id = "secondary-publication" },
                PublicationType = MetadataV2LayerType.StacCollection,
                IsPrimary = false
            }]
        });
        using var listed = await ReadContentAsync("?itemType=layer");
        Assert.Equal(1, listed.RootElement.GetProperty("total").GetInt32());
        Assert.Equal("publication", Assert.Single(listed.RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/content")]
    [Endpoint("GET /api/v1/console/content/{id}")]
    public async Task GetContent_DuplicatePublicationAcrossServices_DoesNotExposeRestrictedIdentity()
    {
        var graph = Graph();
        _provider.SetGraph(graph with
        {
            Services = [graph.Services[0], graph.Services[0] with
            {
                Metadata = graph.Services[0].Metadata with { Id = "service-b", Name = "other" },
                PublicName = "Other"
            }],
            Resources = [graph.Resources[0] with { AccessPolicy = new() { AllowedRoles = ["survey-reader"] } },
                graph.Resources[0] with { Metadata = graph.Resources[0].Metadata with { Id = "resource-b" } }],
            Publications = [graph.Publications[0], graph.Publications[0] with
            {
                ServiceId = "service-b", ResourceId = "resource-b"
            }]
        });
        using var listed = await ReadContentAsync(reader: _reader);
        Assert.Equal(0, listed.RootElement.GetProperty("total").GetInt32());
        using var denied = await _reader.GetAsync("/api/v1/console/content/publication");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
    }

    [IntegrationTest]
    [Endpoint("GET /sharing/rest/search")]
    public async Task SearchPortal_DuplicateServiceId_PreservesCanonicalAccessPolicy()
    {
        var graph = Graph();
        _provider.SetGraph(graph with
        {
            Services = [graph.Services[0] with { AccessPolicy = new() { AllowedRoles = ["survey-reader"] } },
                graph.Services[0] with { Metadata = graph.Services[0].Metadata with { Title = "Readable duplicate" } }]
        });
        using var anonymous = _fixture.CreateClient();
        using var response = await anonymous.GetAsync("/sharing/rest/search?f=json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(0, payload.RootElement.GetProperty("total").GetInt32());
        Assert.Empty(payload.RootElement.GetProperty("results").EnumerateArray());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/content")]
    public async Task GetContent_CollectionPublicationWithoutExplicitPath_OmitsUnresolvedLayerUrl()
    {
        var graph = Graph();
        _provider.SetGraph(graph with
        {
            Services = [graph.Services[0] with { Protocols = [ServiceProtocols.OgcFeatures], Route = "/ogc/features" }],
            Publications = [graph.Publications[0] with
            {
                LayerIndex = null,
                ServiceLocalId = "parcels",
                Identifier = new() { Value = "parcels" }
            }]
        });
        using var result = await ReadContentAsync("?itemType=layer");
        var item = Assert.Single(result.RootElement.GetProperty("items").EnumerateArray());
        Assert.False(item.GetProperty("typeMetadata").TryGetProperty("url", out _));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/content/{id}")]
    public async Task GetContent_PublicationText_DescribesTheLayerLikeEveryProtocol()
    {
        var graph = Graph();
        _provider.SetGraph(graph with
        {
            Publications = [graph.Publications[0] with
            {
                Metadata = graph.Publications[0].Metadata with
                {
                    Title = "Published parcels",
                    Description = "Parcels as published",
                },
                TitleOverride = null,
            }],
        });

        using var response = await _admin.GetAsync("/api/v1/console/content/publication");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var detail = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        var data = detail.RootElement.GetProperty("data");
        Assert.Equal("Published parcels", data.GetProperty("title").GetString());
        Assert.Equal("Parcels as published", data.GetProperty("description").GetString());
    }

    private async Task<string> IssueNamedUserTokenAsync()
    {
        var issued = await _fixture.Services.GetRequiredService<IPortalTokenIssuer>().IssueAsync(
            new PortalTokenIssueRequest(
                "portal-viewer",
                "portal-viewer",
                TenantId: null,
                Roles: ["viewer"],
                PortalTokenClientType.Referer,
                "https://portal.test",
                DateTimeOffset.UtcNow.AddMinutes(30)),
            CancellationToken.None);
        return issued.Token;
    }

    private async Task<JsonDocument> ReadContentAsync(string suffix = "", HttpClient? reader = null)
    {
        using var response = await (reader ?? _admin).GetAsync("/api/v1/console/content" + suffix);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var envelope = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return JsonDocument.Parse(envelope.RootElement.GetProperty("data").GetRawText());
    }
}
