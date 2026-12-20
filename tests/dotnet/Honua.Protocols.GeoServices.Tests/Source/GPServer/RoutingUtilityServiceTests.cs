// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Middleware;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Server.Tests.Features.Protocols.GeoServices.NAServer;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GPServer;

[Collection("Database.GeoServicesCatalog")]
[Protocol(TestProtocols.GPServer)]
public sealed class RoutingUtilityServiceTests : IClassFixture<NAServerEndpointTestsFixture>
{
    private readonly WebAppFixture _fixture;

    public RoutingUtilityServiceTests(NAServerEndpointTestsFixture wrapper)
    {
        _fixture = wrapper.App;
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer")]
    public async Task RoutingRoot_WithoutCatalogPublication_ListsOnlySupportedSynchronousTools()
    {
        using var response = await _fixture.Client.GetAsync("/rest/services/Routing/GPServer?f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.TryGetProperty("error", out _).Should().BeFalse();
        root.GetProperty("executionType").GetString().Should().Be("esriExecutionTypeSynchronous");
        root.GetProperty("capabilities").GetString().Should().BeEmpty();
        root.GetProperty("resultMapServerName").GetString().Should().BeEmpty();
        var tasks = root.GetProperty("tasks").EnumerateArray().Select(task => task.GetString()).ToArray();
        tasks.Should().Equal("FindRoutes", "GenerateServiceAreas", "GetTravelModes", "GetToolInfo");
        foreach (var task in tasks)
        {
            using var taskResponse = await _fixture.Client.GetAsync($"/rest/services/Routing/GPServer/{task}?f=json");
            using var taskDocument = JsonDocument.Parse(await taskResponse.Content.ReadAsStringAsync());
            taskDocument.RootElement.GetProperty("name").GetString().Should().Be(task);
            taskDocument.RootElement.GetProperty("executionType").GetString().Should().Be("esriExecutionTypeSynchronous");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer")]
    public async Task RoutingRoot_PostAndAlias_ReturnsTheSameDescriptor()
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["f"] = "json" });
        using var response = await _fixture.Client.PostAsync("/arcgis/rest/services/routing/GPServer", content);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("tasks").EnumerateArray().Select(task => task.GetString())
            .Should().Equal("FindRoutes", "GenerateServiceAreas", "GetTravelModes", "GetToolInfo");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer")]
    public async Task OrdinaryUnknownService_DoesNotBecomeARoutingService()
    {
        await AssertErrorAsync(_fixture.Client, "/rest/services/not-a-published-service/GPServer?f=json", 404);
        await AssertErrorAsync(_fixture.Client, "/rest/services/Routing/GPServer/geometry.buffer?f=json", 404);
        await AssertErrorAsync(_fixture.Client, "/rest/services/Routing/GPServer?f=html", 400);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer")]
    public async Task RoutingRoot_RouteUnsupported_OmitsToolAndRejectsItsMetadataAndExecution()
    {
        var fixture = await CreateFixtureAsync(new RoutingProviderCapabilities(SupportsRoute: false, SupportsServiceArea: true));
        try
        {
            using var response = await fixture.Client.GetAsync("/rest/services/Routing/GPServer?f=json");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("tasks").EnumerateArray().Select(task => task.GetString())
                .Should().Equal("GenerateServiceAreas", "GetTravelModes", "GetToolInfo");
            await AssertErrorAsync(fixture.Client, "/rest/services/Routing/GPServer/FindRoutes?f=json", 404);
            await AssertErrorAsync(fixture.Client, "/rest/services/Routing/GPServer/FindRoutes/execute?f=json", 404);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer")]
    public async Task RoutingRoot_NoSynchronousCapabilities_DoesNotAdvertiseAnAvailableService()
    {
        var fixture = await CreateFixtureAsync(new RoutingProviderCapabilities(SupportsRoute: false, SupportsServiceArea: false));
        try
        {
            await AssertErrorAsync(fixture.Client, "/rest/services/Routing/GPServer?f=json", 404);
            foreach (var task in new[] { "FindRoutes", "GenerateServiceAreas", "GetTravelModes", "GetToolInfo" })
            {
                await AssertErrorAsync(fixture.Client, $"/rest/services/Routing/GPServer/{task}?f=json", 404);
                await AssertErrorAsync(fixture.Client, $"/rest/services/Routing/GPServer/{task}/execute?f=json", 404);
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer")]
    public async Task ExistingPrivateRoutingService_RootTaskAndExecuteKeepItsAccessPolicy()
    {
        var fixture = await CreateCatalogCollisionFixtureAsync(gpServerEnabled: true);
        try
        {
            // GeoServices represents a missing credential as body error 499 (TokenRequired),
            // while retaining HTTP 200 for GSR clients' authentication flow.
            await AssertErrorAsync(fixture.Client, "/rest/services/Routing/GPServer?f=json", 499);
            await AssertErrorAsync(fixture.Client, "/rest/services/Routing/GPServer/GetTravelModes?f=json", 499);
            await AssertErrorAsync(fixture.Client, "/rest/services/Routing/GPServer/FindRoutes/execute?f=json", 499);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer")]
    public async Task ExistingProtocolDisabledRoutingService_RootTaskAndExecuteDoNotFallBackToProvider()
    {
        var fixture = await CreateCatalogCollisionFixtureAsync(gpServerEnabled: false);
        try
        {
            await AssertErrorAsync(fixture.Client, "/rest/services/Routing/GPServer?f=json", 404);
            await AssertErrorAsync(fixture.Client, "/rest/services/Routing/GPServer/GetTravelModes?f=json", 404);
            await AssertErrorAsync(fixture.Client, "/rest/services/Routing/GPServer/FindRoutes/execute?f=json", 404);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTheory]
    [InlineData("")]
    [InlineData("/arcgis")]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer")]
    public async Task ExistingPrivateRoutingStableId_RootTaskAndExecuteKeepItsAccessPolicy(string mount)
    {
        var fixture = await CreateCatalogCollisionFixtureAsync(gpServerEnabled: true, stableIdCollision: true);
        try
        {
            // GeoServices represents a missing credential as body error 499 (TokenRequired),
            // while retaining HTTP 200 for GSR clients' authentication flow.
            await AssertErrorAsync(fixture.Client, $"{mount}/rest/services/Routing/GPServer?f=json", 499);
            await AssertErrorAsync(fixture.Client, $"{mount}/rest/services/Routing/GPServer/GetTravelModes?f=json", 499);
            await AssertErrorAsync(fixture.Client, $"{mount}/rest/services/Routing/GPServer/FindRoutes/execute?f=json", 499);
            // Stable IDs are ordinal. The lowercase route is absent, and must not
            // create a public synthetic alias for the private uppercase ID.
            await AssertErrorAsync(fixture.Client, $"{mount}/rest/services/routing/GPServer?f=json", 404);
            await AssertErrorAsync(fixture.Client, $"{mount}/rest/services/routing/GPServer/GetTravelModes?f=json", 404);
            await AssertErrorAsync(fixture.Client, $"{mount}/rest/services/routing/GPServer/FindRoutes/execute?f=json", 404);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer")]
    public async Task ExistingProtocolDisabledRoutingStableId_RootTaskAndExecuteDoNotFallBackToProvider()
    {
        var fixture = await CreateCatalogCollisionFixtureAsync(gpServerEnabled: false, stableIdCollision: true);
        try
        {
            await AssertErrorAsync(fixture.Client, "/rest/services/Routing/GPServer?f=json", 404);
            await AssertErrorAsync(fixture.Client, "/rest/services/Routing/GPServer/GetTravelModes?f=json", 404);
            await AssertErrorAsync(fixture.Client, "/rest/services/Routing/GPServer/FindRoutes/execute?f=json", 404);
            await AssertErrorAsync(fixture.Client, "/rest/services/routing/GPServer?f=json", 404);
            await AssertErrorAsync(fixture.Client, "/rest/services/routing/GPServer/GetTravelModes?f=json", 404);
            await AssertErrorAsync(fixture.Client, "/rest/services/routing/GPServer/FindRoutes/execute?f=json", 404);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTheory]
    [InlineData("Network", "Routing", "")]
    [InlineData("Network", "Routing", "/arcgis")]
    [InlineData(null, "Directions", "")]
    [InlineData(null, "Directions", "/arcgis")]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer")]
    public async Task AnonymousRoutingService_NoncanonicalLogicalRootIsRejectedAndCanonicalPathWorks(
        string? folderName, string publicName, string mount)
    {
        var fixture = await CreateCatalogCollisionFixtureAsync(gpServerEnabled: true);
        try
        {
            var graph = fixture.GetCurrentV2GraphSnapshot().Graph;
            var service = graph.Services.Single() with
            {
                PublicName = publicName,
                FolderId = folderName is null ? null : "routing-folder",
                AccessPolicy = new AccessPolicy { AllowAnonymous = true }
            };
            var provider = (TestMetadataV2GraphProvider)fixture.GetService<IMetadataV2GraphProvider>();
            provider.SetGraph(graph with
            {
                Folders = folderName is null ? [] : [new() { Metadata = new() { Id = "routing-folder", Name = folderName } }],
                Services = [service]
            }, schema: fixture.CurrentSchema);

            foreach (var logicalName in new[] { "Routing", "routing" })
            {
                foreach (var suffix in new[] { "", "/GetTravelModes", "/FindRoutes/execute" })
                {
                    await AssertErrorAsync(fixture.Client, $"{mount}/rest/services/{logicalName}/GPServer{suffix}?f=json", 404);
                }
            }

            var canonicalPath = folderName is null ? publicName : $"{folderName}/{publicName}";
            using var root = await fixture.Client.GetAsync($"{mount}/rest/services/{canonicalPath}/GPServer?f=json");
            root.StatusCode.Should().Be(HttpStatusCode.OK);
            using var rootDocument = JsonDocument.Parse(await root.Content.ReadAsStringAsync());
            rootDocument.RootElement.TryGetProperty("error", out _).Should().BeFalse();
            rootDocument.RootElement.GetProperty("serviceDescription").GetString().Should()
                .Be($"Geoprocessing service for {publicName}");
            using var task = await fixture.Client.GetAsync($"{mount}/rest/services/{canonicalPath}/GPServer/GetTravelModes?f=json");
            task.StatusCode.Should().Be(HttpStatusCode.OK);
            using var taskDocument = JsonDocument.Parse(await task.Content.ReadAsStringAsync());
            taskDocument.RootElement.GetProperty("name").GetString().Should().Be("GetTravelModes");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task<WebAppFixture> CreateCatalogCollisionFixtureAsync(bool gpServerEnabled, bool stableIdCollision = false)
    {
        var graph = new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata
                    {
                        Id = stableIdCollision ? "Routing" : "svc-private-routing",
                        Name = stableIdCollision ? "Private Route" : "Routing"
                    },
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                    Protocols = gpServerEnabled ? ["GPServer"] : ["FeatureServer"],
                    AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["routing-reader"] }
                }
            ]
        };
        var provider = new TestMetadataV2GraphProvider(
            graph,
            "routing-collision",
            ambientSchemaAccessor: static () => SchemaContext.AmbientCurrentSchema);
        var fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<IMetadataV2GraphProvider>();
            services.AddSingleton<IMetadataV2GraphProvider>(provider);
            services.RemoveAll<IRoutingProvider>();
            services.AddScoped<IRoutingProvider, TestRoutingProvider>();
        });
        fixture.ConfigureWebHost(builder => builder.UseSetting("HONUA_DEV_AUTH", "false"));
        await fixture.InitializeAsync();
        return fixture;
    }

    private static async Task<WebAppFixture> CreateFixtureAsync(RoutingProviderCapabilities capabilities)
    {
        var fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<IRoutingProvider>();
            services.AddScoped<IRoutingProvider>(_ => new TestRoutingProvider(capabilities));
        });
        await fixture.InitializeAsync();
        return fixture;
    }

    private static async Task AssertErrorAsync(HttpClient client, string path, int expectedCode)
    {
        using var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(expectedCode);
    }
}
