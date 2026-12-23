// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class ReplicaManagementEndpointTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Sync"]);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    private static string ListPath(string serviceId) =>
        $"/api/v1/admin/services/{serviceId}/replicas";

    private static string DetailPath(string serviceId, string replicaId) =>
        $"/api/v1/admin/services/{serviceId}/replicas/{replicaId}";

    private Task<string> CreateReplicaAsync(string replicaName)
        => CreateReplicaAsync(_fixture, replicaName);


    private static async Task<ApiResponse<ReplicaManagementListResponse>?> ReadListAsync(HttpResponseMessage response)
    {
        var content = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize(
            content,
            ReplicaManagementJsonContext.Default.ApiResponseReplicaManagementListResponse);
    }

    [IntegrationTest]
    [Operation(Operations.ListReplicas)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/replicas")]
    public async Task ListReplicas_WhenNoneRegistered_ReturnsEmptyCollection()
    {
        // Inline the route literal here (rather than only via the ListPath helper) so the
        // EndpointRegistry drift scanner — which inspects integration-test method bodies for a
        // same-method HTTP request to each registered route — detects this endpoint as backed.
        var response = await _fixture.Client.GetAsync(
            $"/api/v1/admin/services/{WebAppFixture.TestServiceId}/replicas");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadListAsync(response);
        body.Should().NotBeNull();
        body!.Success.Should().BeTrue();
        body.Data.Should().NotBeNull();
        body.Data!.ServiceId.Should().Be(WebAppFixture.TestServiceId);
        body.Data.Replicas.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.ListReplicas)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/replicas")]
    public async Task ListReplicas_AfterCreate_ReturnsRegisteredReplica()
    {
        var replicaId = await CreateReplicaAsync("OperatorReviewReplica");

        var response = await _fixture.Client.GetAsync(ListPath(WebAppFixture.TestServiceId));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadListAsync(response);
        body.Should().NotBeNull();
        body!.Data.Should().NotBeNull();

        var match = body.Data!.Replicas.Should().ContainSingle(r => r.ReplicaId == replicaId).Subject;
        match.ReplicaName.Should().Be("OperatorReviewReplica");
        match.ServiceId.Should().Be(WebAppFixture.TestServiceId);
        match.SyncModel.Should().Be("perReplica");
        match.LayerIds.Should().Contain(0);
    }

    [IntegrationTest]
    [Operation(Operations.ListReplicas)]
    [Operation(Operations.ReplicaInfo)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/replicas")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/replicas")]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/replicas/{replicaId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/replicas/{replicaId}")]
    public async Task Replica_CreatedThroughTheServicesNameOrId_IsFoundThroughEither()
    {
        var resolved = await _fixture.GetService<IResourceValidator>()
            .ValidateServiceV2Async(WebAppFixture.TestServiceId, MetadataV2ServiceProtocols.FeatureServer);
        string[] addresses = [resolved.Resource!.Metadata.Id, resolved.Resource.Metadata.Name];
        addresses.Should().OnlyHaveUniqueItems();
        var replicaIds = new List<string>();
        foreach (var address in addresses)
        {
            replicaIds.Add(await CreateReplicaAsync(_fixture, $"through-{address}", address));
        }

        foreach (var address in addresses)
        {
            (await ReadAsync(ListPath(address))).Should().ContainAll(replicaIds);
            (await ReadAsync($"/rest/services/{address}/FeatureServer/replicas?f=json")).Should().ContainAll(replicaIds);
            foreach (var replicaId in replicaIds)
            {
                (await ReadAsync(DetailPath(address, replicaId))).Should().Contain("through-");
                (await ReadAsync($"/rest/services/{address}/FeatureServer/replicas/{replicaId}?f=json")).Should().Contain("through-");
            }
        }
    }

    private async Task<string> ReadAsync(string path)
    {
        using var response = await _fixture.Client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }

    [IntegrationTest]
    [Operation(Operations.ListReplicas)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/replicas")]
    public async Task ListReplicas_ForUnknownService_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(ListPath("does-not-exist"));

        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.ListReplicas)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/replicas")]
    public async Task ListReplicas_WithoutAdminAuthorization_IsRejected()
    {
        // The admin replica-management group is gated by RequireAdminAuthorization.
        // Disable the dev-auth bypass (which the default shared fixture enables) so the
        // authorization requirement is actually enforced, while staying in the Test
        // environment so configuration validation still passes.
        var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });
        await fixture.InitializeAsync();

        try
        {
            fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Sync"]);

            // Assert the admin half against a replica that actually exists. The old form
            // (`NotBe(401)` + `NotBe(403)`) was satisfied by 400, 404 or 500 — it proved the
            // middleware ran, not that an admin can list replicas.
            var replicaId = await CreateReplicaAsync(fixture, "AuthorizedListReplica");

            var anonymousClient = fixture.CreateClient();

            var response = await anonymousClient.GetAsync(ListPath(WebAppFixture.TestServiceId));

            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            var adminResponse = await fixture.CreateAdminClient().GetAsync(ListPath(WebAppFixture.TestServiceId));
            adminResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await ReadListAsync(adminResponse);
            body!.Data!.Replicas.Should().ContainSingle(replica => replica.ReplicaId == replicaId);

            // The direction the "admin-only" claim actually rests on. An authenticated
            // principal that is not an admin must be forbidden, not merely unauthenticated.
            // Only anonymous 401 was covered before, which a route with no admin gate at all
            // would also have produced.
            using var nonAdminClient = await CreateAuthenticatedNonAdminClientAsync(fixture, "list-non-admin");
            var nonAdminResponse = await nonAdminClient.GetAsync(ListPath(WebAppFixture.TestServiceId));
            nonAdminResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await nonAdminResponse.Content.ReadAsStringAsync()).Should().NotContain(
                replicaId,
                "a forbidden principal must not learn which replicas exist");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ReplicaInfo)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/replicas/{replicaId}")]
    public async Task GetReplica_ForRegisteredReplica_ReturnsDetail()
    {
        var replicaId = await CreateReplicaAsync("DetailReplica");

        // Inline the route literal here (rather than only via the DetailPath helper) so the
        // EndpointRegistry drift scanner detects this endpoint as backed by an HTTP request.
        var response = await _fixture.Client.GetAsync(
            $"/api/v1/admin/services/{WebAppFixture.TestServiceId}/replicas/{replicaId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        var body = JsonSerializer.Deserialize(
            content,
            ReplicaManagementJsonContext.Default.ApiResponseReplicaManagementDetail);

        body.Should().NotBeNull();
        body!.Success.Should().BeTrue();
        body.Data.Should().NotBeNull();
        body.Data!.ReplicaId.Should().Be(replicaId);
        body.Data.ReplicaName.Should().Be("DetailReplica");
        body.Data.ServiceId.Should().Be(WebAppFixture.TestServiceId);
        body.Data.SyncModel.Should().Be("perReplica");
        body.Data.LayerIds.Should().Contain(0);
        body.Data.LastSyncGeneration.Should().BeGreaterThanOrEqualTo(0);
    }

    [IntegrationTest]
    [Operation(Operations.ReplicaInfo)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/replicas/{replicaId}")]
    public async Task GetReplica_ForUnknownReplica_ReturnsNotFound()
    {
        var response = await _fixture.Client.GetAsync(
            DetailPath(WebAppFixture.TestServiceId, "00000000000000000000000000000000"));

        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.ReplicaInfo)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/replicas/{replicaId}")]
    public async Task GetReplica_WithoutAdminAuthorization_IsRejected()
    {
        var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });
        await fixture.InitializeAsync();

        try
        {
            fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: ["Query", "Sync"]);

            // The previous form asked for the all-zeros replicaId — the same literal
            // GetReplica_ForUnknownReplica_ReturnsNotFound uses to assert a 404 — so the admin
            // half was guaranteed vacuous: it proved only that auth ran before the 404.
            var replicaId = await CreateReplicaAsync(fixture, "AuthorizedDetailReplica");

            var anonymousClient = fixture.CreateClient();

            var response = await anonymousClient.GetAsync(
                DetailPath(WebAppFixture.TestServiceId, replicaId));

            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            var adminResponse = await fixture.CreateAdminClient().GetAsync(
                DetailPath(WebAppFixture.TestServiceId, replicaId));
            adminResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            (await adminResponse.Content.ReadAsStringAsync()).Should().Contain(replicaId);

            using var nonAdminClient = await CreateAuthenticatedNonAdminClientAsync(fixture, "detail-non-admin");
            var nonAdminResponse = await nonAdminClient.GetAsync(
                DetailPath(WebAppFixture.TestServiceId, replicaId));
            nonAdminResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task<HttpClient> CreateAuthenticatedNonAdminClientAsync(
        WebAppFixture fixture,
        string keyName)
    {
        var apiKeyStore = fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var key = await apiKeyStore.CreateAsync(
            keyName,
            [$"write:{WebAppFixture.TestServiceId}"],
            null,
            null,
            CancellationToken.None);

        return fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", key.Key));
    }

    private static async Task<string> CreateReplicaAsync(
        WebAppFixture fixture, string replicaName, string serviceId = WebAppFixture.TestServiceId)
    {
        var payload = JsonSerializer.Serialize(new
        {
            replicaName,
            layers = "0",
            syncModel = "perReplica",
            f = "json"
        });

        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        var response = await fixture.CreateAdminClient().PostAsync(
            $"/rest/services/{serviceId}/FeatureServer/createReplica",
            requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);
        return document.RootElement.GetProperty("replicaID").GetString()!;
    }
}
