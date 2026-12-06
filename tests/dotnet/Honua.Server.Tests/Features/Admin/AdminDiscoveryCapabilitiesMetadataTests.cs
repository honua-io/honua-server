// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class AdminDiscoveryCapabilitiesMetadataTests : IAsyncLifetime
{
    private const string ServiceDiscoveryPath = "/api/v1/admin/services/test/discovery";

    private readonly WebAppFixture _fixture = RecordingMetadataHistoryStore.CreateHistoryFixture();

    public Task InitializeAsync() => _fixture.InitializeAsync();
    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/discovery")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/discovery")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/history")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    [InterfaceOperation(TestProtocols.Wms13, "GetCapabilities")]
    [Endpoint("GET /ogc/services/{serviceId}/wcs")]
    [InterfaceOperation(TestProtocols.Wcs201, "GetCapabilities")]
    public async Task UpdateServiceDiscovery_WritesCapabilitiesMetadataAndRecordsHistory()
    {
        var client = _fixture.CreateAdminClient();
        var before = await ReadAsync(client, ServiceDiscoveryPath);

        var response = await PutAsync(client, ServiceDiscoveryPath, BuildCapabilitiesRequest(before.Etag));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var saved = await ReadAsync(client, ServiceDiscoveryPath);
        AssertCapabilitiesFields(saved);
        await AssertWmsCapabilitiesAsync(client);
        await AssertWcsCapabilitiesAsync(client);
        await AssertServiceHistoryRecordedAsync(client);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/discovery")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/discovery")]
    public async Task UpdateServiceDiscovery_OmittedGovernanceFields_PreservesStoredValues()
    {
        var client = _fixture.CreateAdminClient();
        var seeded = await SeedServiceGovernanceAsync(client);
        seeded.License.Should().Be("proprietary");

        var partial = await PutAsync(client, ServiceDiscoveryPath, new DiscoveryMetadataUpdateRequest
        {
            Etag = seeded.Etag,
            Title = "Renamed Service",
            Description = "Updated text",
            Keywords = ["parcels"],
        });
        partial.StatusCode.Should().Be(HttpStatusCode.OK);

        var preserved = await ReadAsync(client, ServiceDiscoveryPath);
        preserved.Title.Should().Be("Renamed Service");
        preserved.License.Should().Be("proprietary");
        preserved.Attribution.Should().Be("County GIS");
        preserved.Publisher.Should().Be("County Office");
        preserved.Fees.Should().Be("Standard schedule");
        preserved.AccessConstraints.Should().Be("Internal only");
        preserved.ContactPoint!.Email.Should().Be("steward@example.com");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/discovery")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/discovery")]
    public async Task UpdateLayerDiscovery_OmittedTitleAndKeywords_KeepsThemAndExplicitNullClearsDescription()
    {
        var client = _fixture.CreateAdminClient();
        const string path = "/api/v1/admin/metadata/layers/0/discovery";
        var initial = await ReadAsync(client, path);
        var seeded = await PutAsync(client, path, new DiscoveryMetadataUpdateRequest
        {
            Etag = initial.Etag,
            Title = "Parcels",
            Description = "Tax parcels",
            Keywords = ["parcels", "tax"],
        });
        seeded.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await ReadAsync(client, path);

        using var partial = new StringContent(
            $$"""{"etag":"{{JsonEncodedText.Encode(stored.Etag)}}","description":null}""", Encoding.UTF8, "application/json");
        var response = await client.PutAsync(path, partial);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var saved = await ReadAsync(client, path);
        saved.Title.Should().Be("Parcels");
        saved.Keywords.Should().Equal("parcels", "tax");
        saved.Description.Should().BeNull();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/discovery")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/discovery")]
    public async Task UpdateServiceDiscovery_EmptyGovernanceAndContact_ClearsStoredValues()
    {
        var client = _fixture.CreateAdminClient();
        var seeded = await SeedServiceGovernanceAsync(client);

        var clearResp = await PutAsync(client, ServiceDiscoveryPath, BuildClearRequest(seeded.Etag));
        clearResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var cleared = await ReadAsync(client, ServiceDiscoveryPath);
        cleared.License.Should().BeNull();
        cleared.Attribution.Should().BeNull();
        cleared.Publisher.Should().BeNull();
        cleared.Fees.Should().BeNull();
        cleared.AccessConstraints.Should().BeNull();
        cleared.ContactPoint.Should().BeNull();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/discovery")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/discovery")]
    public async Task UpdateLayerDiscovery_RoundTripsGovernanceAndContactMetadata()
    {
        var client = _fixture.CreateAdminClient();
        const string path = "/api/v1/admin/metadata/layers/0/discovery";
        var before = await ReadAsync(client, path);

        var response = await PutAsync(client, path, new DiscoveryMetadataUpdateRequest
        {
            Etag = before.Etag,
            Title = "Layer Title",
            Description = "Layer description",
            Keywords = ["layer"],
            License = "MIT",
            Attribution = "Open Data Team",
            Publisher = "City GIS",
            Fees = "Free",
            AccessConstraints = "None",
            ContactPoint = new DiscoveryContactPoint { Name = "Layer Steward", Email = "layer@example.com" },
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await ReadAsync(client, path);
        saved.License.Should().Be("MIT");
        saved.Attribution.Should().Be("Open Data Team");
        saved.Publisher.Should().Be("City GIS");
        saved.Fees.Should().Be("Free");
        saved.AccessConstraints.Should().Be("None");
        saved.ContactPoint.Should().BeEquivalentTo(new DiscoveryContactPoint { Name = "Layer Steward", Email = "layer@example.com" });
    }

    [IntegrationTheory]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/discovery")]
    [InlineData("{\"etag\":\"stale\",\"license\":\"not a valid spdx!!!\"}")]
    [InlineData("{\"etag\":\"stale\",\"contactPoint\":{\"email\":\"not-an-email\"}}")]
    [InlineData("{\"etag\":\"stale\",\"contactPoint\":{\"url\":\"javascript:alert(1)\"}}")]
    [InlineData("{\"etag\":\"stale\",\"contactPoint\":{\"url\":\"https://user:pass@example.com\"}}")]
    [InlineData("{\"etag\":\"stale\",\"contactPoint\":{\"phone\":\"call me maybe\"}}")]
    [InlineData("{\"etag\":\"stale\",\"attribution\":\"bad\\u0007attr\"}")]
    [InlineData("{\"etag\":\"stale\",\"fees\":\"bad\\u0007fee\"}")]
    public async Task UpdateServiceDiscovery_InvalidGovernanceInput_ReturnsBadRequestWithoutMutating(string json)
    {
        var revision = _fixture.GetCurrentV2GraphSnapshot().Revision;
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await _fixture.CreateAdminClient().PutAsync(ServiceDiscoveryPath, content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _fixture.GetCurrentV2GraphSnapshot().Revision.Should().Be(revision);
    }

    private static DiscoveryMetadataUpdateRequest BuildCapabilitiesRequest(string etag) => new()
    {
        Etag = etag,
        Title = "County Parcels",
        Description = "Authoritative tax parcels.",
        Keywords = ["parcels", "cadastre"],
        License = "CC-BY-4.0",
        Attribution = "County GIS Department",
        Publisher = "County Geospatial Office",
        Fees = "No fee for public access",
        AccessConstraints = "Attribution required for redistribution",
        ContactPoint = new DiscoveryContactPoint
        {
            Name = "GIS Operations",
            Email = "ops@example.com",
            Url = "https://gis.example.com/contact",
            Phone = "+1 (555) 010-2000",
        },
    };

    private static DiscoveryMetadataUpdateRequest BuildClearRequest(string etag) => new()
    {
        Etag = etag,
        Title = "Initial Service",
        Description = "Initial",
        Keywords = ["parcels"],
        License = "",
        Attribution = "",
        Publisher = "",
        Fees = "",
        AccessConstraints = "",
        ContactPoint = new DiscoveryContactPoint(),
    };

    private static async Task<DiscoveryMetadataResponse> SeedServiceGovernanceAsync(HttpClient client)
    {
        var initial = await ReadAsync(client, ServiceDiscoveryPath);
        var seedResp = await PutAsync(client, ServiceDiscoveryPath, new DiscoveryMetadataUpdateRequest
        {
            Etag = initial.Etag,
            Title = "Initial Service",
            Description = "Initial",
            Keywords = ["parcels"],
            License = "Proprietary",
            Attribution = "County GIS",
            Publisher = "County Office",
            Fees = "Standard schedule",
            AccessConstraints = "Internal only",
            ContactPoint = new DiscoveryContactPoint
            {
                Name = "Steward",
                Email = "steward@example.com",
                Url = "https://example.com",
                Phone = "+1-555-0101",
            },
        });
        seedResp.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadAsync(client, ServiceDiscoveryPath);
    }

    private static void AssertCapabilitiesFields(DiscoveryMetadataResponse saved)
    {
        saved.License.Should().Be("CC-BY-4.0");
        saved.Attribution.Should().Be("County GIS Department");
        saved.Publisher.Should().Be("County Geospatial Office");
        saved.Fees.Should().Be("No fee for public access");
        saved.AccessConstraints.Should().Be("Attribution required for redistribution");
        saved.ContactPoint.Should().BeEquivalentTo(new DiscoveryContactPoint
        {
            Name = "GIS Operations",
            Email = "ops@example.com",
            Url = "https://gis.example.com/contact",
            Phone = "+1 (555) 010-2000",
        });
    }

    private static async Task AssertServiceHistoryRecordedAsync(HttpClient client)
    {
        using var historyResp = await client.GetAsync("/api/v1/admin/services/test/history?limit=20");
        historyResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var historyJson = await historyResp.Content.ReadAsStringAsync();
        var history = JsonSerializer.Deserialize(historyJson, DiscoveryMetadataJsonContext.Default.ApiResponseMetadataFieldHistoryResponse)?.Data;
        history.Should().NotBeNull();
        history!.Items.Should().Contain(entry => entry.FieldPath.SequenceEqual(new[] { "license" }));
        history.Items.Should().Contain(entry => entry.FieldPath.SequenceEqual(new[] { "fees" }));
        history.Items.Should().Contain(entry => entry.FieldPath.SequenceEqual(new[] { "accessConstraints" }));
        history.Items.Should().Contain(entry => entry.FieldPath.SequenceEqual(new[] { "contactPoint", "email" }));
    }

    private static async Task AssertWmsCapabilitiesAsync(HttpClient client)
    {
        using var capabilities = await client.GetAsync("/ogc/services/test/wms?SERVICE=WMS&REQUEST=GetCapabilities");
        capabilities.StatusCode.Should().Be(HttpStatusCode.OK);
        var xml = XDocument.Parse(await capabilities.Content.ReadAsStringAsync());
        var service = xml.Descendants().Single(element => element.Name.LocalName == "Service");
        service.Descendants().Single(element => element.Name.LocalName == "ContactElectronicMailAddress").Value
            .Should().Be("ops@example.com");
        service.Descendants().Single(element => element.Name.LocalName == "ContactPerson").Value
            .Should().Be("GIS Operations");
        service.Descendants().Single(element => element.Name.LocalName == "ContactVoiceTelephone").Value
            .Should().Be("+1 (555) 010-2000");
        service.Elements().Single(element => element.Name.LocalName == "Fees").Value
            .Should().Be("No fee for public access");
        service.Elements().Single(element => element.Name.LocalName == "AccessConstraints").Value
            .Should().Be("Attribution required for redistribution");
    }

    private static async Task AssertWcsCapabilitiesAsync(HttpClient client)
    {
        using var capabilities = await client.GetAsync("/ogc/services/test/wcs?SERVICE=WCS&REQUEST=GetCapabilities&VERSION=2.0.1");
        capabilities.StatusCode.Should().Be(HttpStatusCode.OK);
        var xml = XDocument.Parse(await capabilities.Content.ReadAsStringAsync());
        xml.Descendants().Single(element => element.Name.LocalName == "ElectronicMailAddress").Value
            .Should().Be("ops@example.com");
        xml.Descendants().Single(element => element.Name.LocalName == "Fees").Value
            .Should().Be("No fee for public access");
        xml.Descendants().Single(element => element.Name.LocalName == "AccessConstraints").Value
            .Should().Be("Attribution required for redistribution");
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, string path, DiscoveryMetadataUpdateRequest request) =>
        client.PutAsJsonAsync(path, request, DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest);

    private static async Task<DiscoveryMetadataResponse> ReadAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("data").Deserialize<DiscoveryMetadataResponse>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }
}
