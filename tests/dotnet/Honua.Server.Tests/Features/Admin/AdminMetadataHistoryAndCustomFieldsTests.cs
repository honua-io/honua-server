// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class AdminMetadataHistoryAndCustomFieldsTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithProductionJobSubstrate()
        .UseSeed("tests/seed/server.yaml")
        .ConfigureWebHost(builder => builder.UseEnvironment("Test")
            .UseSetting("HONUA_DEV_AUTH", "false")
            .UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword));

    public Task InitializeAsync() => _fixture.InitializeAsync();
    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/custom-fields")]
    [Endpoint("PUT /api/v1/admin/metadata/custom-fields")]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/discovery")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/discovery")]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items")]
    public async Task CustomFieldSchemas_RoundTripThroughEditorAndOgcRecordsFacets()
    {
        var admin = _fixture.CreateAdminClient();
        var anon = _fixture.CreateClient();
        (await anon.GetAsync("/api/v1/admin/metadata/custom-fields")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var initial = await ReadCustomFieldsAsync(admin);
        var updateRequest = new UpdateMetadataCustomFieldSchemasRequest
        {
            Etag = initial.Etag,
            Fields =
            [
                new MetadataV2CustomFieldDefinition
                {
                    Name = "steward_dept",
                    Label = "Steward Department",
                    Type = MetadataV2CustomFieldType.Enum,
                    Required = true,
                    ItemKinds = ["dataset"],
                    AllowedValues = ["Planning", "PublicWorks"],
                    Facetable = true
                },
                new MetadataV2CustomFieldDefinition
                {
                    Name = "verified_on",
                    Label = "Verified On",
                    Type = MetadataV2CustomFieldType.Date,
                    Required = false,
                    ItemKinds = ["dataset"],
                    Facetable = false
                }
            ]
        };

        var savedSchemasResponse = await admin.PutAsJsonAsync(
            "/api/v1/admin/metadata/custom-fields",
            updateRequest,
            DiscoveryMetadataJsonContext.Default.UpdateMetadataCustomFieldSchemasRequest);
        savedSchemasResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        // Stale ETag rejected with 409.
        var staleResponse = await admin.PutAsJsonAsync(
            "/api/v1/admin/metadata/custom-fields",
            updateRequest,
            DiscoveryMetadataJsonContext.Default.UpdateMetadataCustomFieldSchemasRequest);
        staleResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);

        // Editor discovery read exposes applicable custom field schema.
        var discoveryBefore = await ReadDiscoveryAsync(admin, "/api/v1/admin/metadata/layers/0/discovery");
        discoveryBefore.CustomFieldSchema.Select(field => field.Name).Should().Equal("steward_dept", "verified_on");

        // Missing required custom field is refused with 400.
        var missingRequired = await admin.PutAsJsonAsync(
            "/api/v1/admin/metadata/layers/0/discovery",
            new DiscoveryMetadataUpdateRequest
            {
                Etag = discoveryBefore.Etag,
                Title = "Parcels",
                Keywords = ["parcels"]
            },
            DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest);
        missingRequired.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Valid custom fields save cleanly and round-trip.
        var saveValid = await admin.PutAsJsonAsync(
            "/api/v1/admin/metadata/layers/0/discovery",
            new DiscoveryMetadataUpdateRequest
            {
                Etag = discoveryBefore.Etag,
                Title = "Parcels",
                Keywords = ["parcels"],
                CustomFields = new Dictionary<string, JsonElement>
                {
                    ["steward_dept"] = JsonSerializer.SerializeToElement("Planning"),
                    ["verified_on"] = JsonSerializer.SerializeToElement("2026-11-21")
                }
            },
            DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest);
        saveValid.StatusCode.Should().Be(HttpStatusCode.OK);

        var discoveryAfter = await ReadDiscoveryAsync(admin, "/api/v1/admin/metadata/layers/0/discovery");
        discoveryAfter.CustomFields["steward_dept"].GetString().Should().Be("Planning");
        discoveryAfter.CustomFields["verified_on"].GetString().Should().Be("2026-11-21");

        // OGC Records exposes customFields, facets, custom.<field> filtering, and q search.
        using var recordsResponse = await admin.GetAsync("/ogc/records/collections/honua-catalog/items?custom.steward_dept=Planning");
        recordsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var recordsDoc = JsonDocument.Parse(await recordsResponse.Content.ReadAsStringAsync());
        recordsDoc.RootElement.GetProperty("numberMatched").GetInt32().Should().BeGreaterThanOrEqualTo(1);
        var facets = recordsDoc.RootElement.GetProperty("facets");
        facets.TryGetProperty("steward_dept", out var deptFacet).Should().BeTrue();
        deptFacet.EnumerateArray().Should().Contain(bucket =>
            bucket.GetProperty("value").GetString() == "Planning" && bucket.GetProperty("count").GetInt32() >= 1);
        facets.TryGetProperty("verified_on", out _).Should().BeFalse();

        // Unknown custom.* filter is rejected with 400.
        using var badFilter = await admin.GetAsync("/ogc/records/collections/honua-catalog/items?custom.unknown_field=foo");
        badFilter.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/history")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/history")]
    public async Task HistoryEndpoints_RequireAuthAndReturnSuccessEnvelope()
    {
        var anon = _fixture.CreateClient();
        (await anon.GetAsync("/api/v1/admin/metadata/layers/0/history")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anon.GetAsync("/api/v1/admin/services/test/history")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var admin = _fixture.CreateAdminClient();
        using var layerHistory = await admin.GetAsync("/api/v1/admin/metadata/layers/0/history?limit=10");
        layerHistory.StatusCode.Should().Be(HttpStatusCode.OK);
        using var layerDoc = JsonDocument.Parse(await layerHistory.Content.ReadAsStringAsync());
        layerDoc.RootElement.GetProperty("data").GetProperty("itemKind").GetString().Should().Be("resources");

        using var serviceHistory = await admin.GetAsync("/api/v1/admin/services/test/history?limit=10");
        serviceHistory.StatusCode.Should().Be(HttpStatusCode.OK);
        using var serviceDoc = JsonDocument.Parse(await serviceHistory.Content.ReadAsStringAsync());
        serviceDoc.RootElement.GetProperty("data").GetProperty("itemKind").GetString().Should().Be("services");

        (await admin.GetAsync("/api/v1/admin/metadata/layers/2147483647/history")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await admin.GetAsync("/api/v1/admin/services/absent-service/history")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/discovery")]
    [Endpoint("POST /api/v1/operations/{id}/submit")]
    public async Task DiscoveryMetadata_ApiKeyDirectWriteAndAgentSubmit_CreateApprovalProposals()
    {
        var admin = _fixture.CreateAdminClient();
        var before = await ReadDiscoveryAsync(admin, "/api/v1/admin/metadata/layers/0/discovery");

        // Create a standard admin API key and an agent API key.
        var standardKey = await CreateApiKeyAsync(admin, "metadata-standard-key", ["admin:read", "admin:write"]);
        var agentKey = await CreateApiKeyAsync(admin, "metadata-agent-key", ["agent", "admin:read", "admin:write"]);

        // Standard API key calling PUT .../discovery directly becomes a proposal (202 Accepted) and does not mutate.
        using var apiKeyClient = _fixture.CreateClient();
        apiKeyClient.DefaultRequestHeaders.Add("X-API-Key", standardKey);
        using var apiKeyResponse = await apiKeyClient.PutAsJsonAsync(
            "/api/v1/admin/metadata/layers/0/discovery",
            new DiscoveryMetadataUpdateRequest
            {
                Etag = before.Etag,
                Title = "Proposed via API key",
                Keywords = ["proposed"]
            },
            DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest);
        apiKeyResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        using var apiKeyDoc = JsonDocument.Parse(await apiKeyResponse.Content.ReadAsStringAsync());
        var apiKeyProposalId = apiKeyDoc.RootElement.GetProperty("data").GetProperty("proposalId").GetString();
        apiKeyProposalId.Should().NotBeNullOrWhiteSpace();
        apiKeyDoc.RootElement.GetProperty("data").GetProperty("status").GetString().Should().Be("AwaitingApproval");

        // Agent submitting through operations API creates a proposal and does not mutate.
        using var agentClient = _fixture.CreateClient();
        agentClient.DefaultRequestHeaders.Add("X-API-Key", agentKey);
        using var opContent = new StringContent(
            JsonSerializer.Serialize(new
            {
                parameters = new Dictionary<string, string?>
                {
                    ["storageLayerId"] = "0",
                    ["etag"] = before.Etag,
                    ["title"] = "Proposed via Agent",
                    ["keywords"] = "[\"agent\"]"
                }
            }),
            Encoding.UTF8,
            "application/json");
        using var agentOpResponse = await agentClient.PostAsync("/api/v1/operations/admin.layer.discovery.set/submit", opContent);
        agentOpResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        using var agentOpDoc = JsonDocument.Parse(await agentOpResponse.Content.ReadAsStringAsync());
        agentOpDoc.RootElement.GetProperty("data").GetProperty("proposalId").GetString().Should().NotBeNullOrWhiteSpace();

        // Neither call mutated the live metadata yet.
        var after = await ReadDiscoveryAsync(admin, "/api/v1/admin/metadata/layers/0/discovery");
        after.Title.Should().Be(before.Title);
    }

    private static async Task<string> CreateApiKeyAsync(HttpClient admin, string name, string[] permissions)
    {
        using var content = new StringContent(
            JsonSerializer.Serialize(new { name, permissions }),
            Encoding.UTF8,
            "application/json");
        using var response = await admin.PostAsync("/api/v1/admin/api-keys", content);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("data").GetProperty("key").GetString()!;
    }

    private static async Task<MetadataCustomFieldSchemasResponse> ReadCustomFieldsAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/admin/metadata/custom-fields");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var envelope = await response.Content.ReadFromJsonAsync(
            DiscoveryMetadataJsonContext.Default.ApiResponseMetadataCustomFieldSchemasResponse);
        return envelope!.Data!;
    }

    private static async Task<DiscoveryMetadataResponse> ReadDiscoveryAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var envelope = await response.Content.ReadFromJsonAsync(
            DiscoveryMetadataJsonContext.Default.ApiResponseDiscoveryMetadataResponse);
        return envelope!.Data!;
    }
}
