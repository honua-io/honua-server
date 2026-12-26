// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class ServiceSettingsEndpointsTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/settings")]
    public async Task GetServiceSettings_GeoprocessingService_AvailableProtocolsAreOnlyGpProtocols()
    {
        var gpServiceName = "gp-settings-test";
        AddService(new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-gp-settings-test", Name = gpServiceName },
            ServiceType = MetadataV2ServiceType.Custom,
            Route = $"/rest/services/{gpServiceName}/GPServer",
            Protocols = [ServiceProtocols.GPServer, ServiceProtocols.OgcApiProcesses],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        });

        var gpResponse = await _client.GetAsync($"/api/v1/admin/services/{gpServiceName}/settings");
        gpResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var gpDocument = JsonDocument.Parse(await gpResponse.Content.ReadAsStringAsync());
        gpDocument.RootElement.GetProperty("data").GetProperty("availableProtocols")
            .EnumerateArray().Select(p => p.GetString())
            .Should().BeEquivalentTo([ServiceProtocols.GPServer, ServiceProtocols.OgcApiProcesses]);

        var dataResponse = await _client.GetAsync("/api/v1/admin/services/test/settings");
        dataResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var dataDocument = JsonDocument.Parse(await dataResponse.Content.ReadAsStringAsync());
        dataDocument.RootElement.GetProperty("data").GetProperty("availableProtocols")
            .EnumerateArray().Select(p => p.GetString())
            .Should().NotContain(ServiceProtocols.GPServer)
            .And.NotContain(ServiceProtocols.OgcApiProcesses);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/protocols")]
    public async Task UpdateProtocols_GeoprocessingService_WithFeatureServer_Returns400()
    {
        var gpServiceName = "gp-protocol-reject";
        AddService(new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-gp-protocol-reject", Name = gpServiceName },
            ServiceType = MetadataV2ServiceType.Custom,
            Route = $"/rest/services/{gpServiceName}/GPServer",
            Protocols = [ServiceProtocols.GPServer, ServiceProtocols.OgcApiProcesses],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        });

        var body = """
            {
              "enabledProtocols": ["FeatureServer"]
            }
            """;
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _client.PutAsync($"/api/v1/admin/services/{gpServiceName}/protocols", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("FeatureServer");
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/protocols")]
    public async Task UpdateProtocols_GeoprocessingService_WithOgcApiProcesses_Returns200()
    {
        var gpServiceName = "gp-protocol-allow";
        AddService(new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-gp-protocol-allow", Name = gpServiceName },
            ServiceType = MetadataV2ServiceType.Custom,
            Route = $"/rest/services/{gpServiceName}/GPServer",
            Protocols = [ServiceProtocols.GPServer],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        });

        var body = """
            {
              "enabledProtocols": ["GPServer", "OGC-API-Processes"]
            }
            """;
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await _client.PutAsync($"/api/v1/admin/services/{gpServiceName}/protocols", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("data").GetProperty("enabledProtocols")
            .EnumerateArray().Select(p => p.GetString())
            .Should().BeEquivalentTo([ServiceProtocols.GPServer, ServiceProtocols.OgcApiProcesses]);
        document.RootElement.GetProperty("data").GetProperty("availableProtocols")
            .EnumerateArray().Select(p => p.GetString())
            .Should().BeEquivalentTo([ServiceProtocols.GPServer, ServiceProtocols.OgcApiProcesses]);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/protocols")]
    public async Task UpdateProtocols_DataService_WithGpProtocols_Returns400()
    {
        var body = """
            {
              "enabledProtocols": ["FeatureServer", "GPServer", "OGC-API-Processes"]
            }
            """;
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        var response = await _client.PutAsync("/api/v1/admin/services/test/protocols", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().Contain(ServiceProtocols.GPServer);
        payload.Should().Contain(ServiceProtocols.OgcApiProcesses);
    }

    private void AddService(MetadataV2Service service)
    {
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var provider = _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>();
        provider.SetGraph(snapshot.Graph with
        {
            Revision = snapshot.Graph.Revision + 1,
            Services = [.. snapshot.Graph.Services, service],
        }, schema: _fixture.MetadataGraphSchema);
    }
}
