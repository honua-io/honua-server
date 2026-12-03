// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class AdminDiscoveryCapabilitiesMetadataTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture().UseSeed("tests/seed/server.yaml")
        .ConfigureWebHost(builder => builder.UseEnvironment("Test")
            .UseSetting("HONUA_DEV_AUTH", "false")
            .UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword))
        .ConfigureServices(services =>
        {
            services.RemoveAll<IMetadataV2GraphStore>();
            services.RemoveAll<IMetadataFieldHistoryStore>();
            services.AddSingleton(sp => new RecordingMetadataHistoryStore(
                sp.GetRequiredService<TestMetadataV2GraphProvider>(),
                sp.GetRequiredService<IMetadataActorProvider>()));
            services.AddSingleton<IMetadataV2GraphStore>(sp => sp.GetRequiredService<RecordingMetadataHistoryStore>());
            services.AddSingleton<IMetadataFieldHistoryStore>(sp => sp.GetRequiredService<RecordingMetadataHistoryStore>());
        });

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
        const string path = "/api/v1/admin/services/test/discovery";
        var before = await ReadAsync(client, path);

        var response = await client.PutAsJsonAsync(path, new DiscoveryMetadataUpdateRequest
        {
            Etag = before.Etag,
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
        }, DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await ReadAsync(client, path);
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

        await AssertWmsCapabilitiesAsync(client);
        await AssertWcsCapabilitiesAsync(client);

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

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/discovery")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/discovery")]
    public async Task UpdateServiceDiscovery_OmittedGovernanceFieldsPreservedAndEmptyStringsClear()
    {
        var client = _fixture.CreateAdminClient();
        const string path = "/api/v1/admin/services/test/discovery";
        var initial = await ReadAsync(client, path);

        var seedResp = await client.PutAsJsonAsync(path, new DiscoveryMetadataUpdateRequest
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
        }, DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest);
        seedResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var seeded = await ReadAsync(client, path);
        seeded.License.Should().Be("proprietary");

        // Omitting governance/contact fields must keep stored values intact.
        var partialResp = await client.PutAsJsonAsync(path, new DiscoveryMetadataUpdateRequest
        {
            Etag = seeded.Etag,
            Title = "Renamed Service",
            Description = "Updated text",
            Keywords = ["parcels"],
        }, DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest);
        partialResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var preserved = await ReadAsync(client, path);
        preserved.Title.Should().Be("Renamed Service");
        preserved.License.Should().Be("proprietary");
        preserved.Attribution.Should().Be("County GIS");
        preserved.Publisher.Should().Be("County Office");
        preserved.Fees.Should().Be("Standard schedule");
        preserved.AccessConstraints.Should().Be("Internal only");
        preserved.ContactPoint!.Email.Should().Be("steward@example.com");

        // Explicit empty strings and empty contactPoint clear stored values.
        var clearResp = await client.PutAsJsonAsync(path, new DiscoveryMetadataUpdateRequest
        {
            Etag = preserved.Etag,
            Title = "Renamed Service",
            Description = "Updated text",
            Keywords = ["parcels"],
            License = "",
            Attribution = "",
            Publisher = "",
            Fees = "",
            AccessConstraints = "",
            ContactPoint = new DiscoveryContactPoint(),
        }, DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest);
        clearResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var cleared = await ReadAsync(client, path);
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

        var response = await client.PutAsJsonAsync(path, new DiscoveryMetadataUpdateRequest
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
            ContactPoint = new DiscoveryContactPoint
            {
                Name = "Layer Steward",
                Email = "layer@example.com",
            },
        }, DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = await ReadAsync(client, path);
        saved.License.Should().Be("MIT");
        saved.Attribution.Should().Be("Open Data Team");
        saved.Publisher.Should().Be("City GIS");
        saved.Fees.Should().Be("Free");
        saved.AccessConstraints.Should().Be("None");
        saved.ContactPoint.Should().BeEquivalentTo(new DiscoveryContactPoint
        {
            Name = "Layer Steward",
            Email = "layer@example.com",
        });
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
        var response = await _fixture.CreateAdminClient().PutAsync("/api/v1/admin/services/test/discovery", content);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _fixture.GetCurrentV2GraphSnapshot().Revision.Should().Be(revision);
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

    private static async Task<DiscoveryMetadataResponse> ReadAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("data").Deserialize<DiscoveryMetadataResponse>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }
}
