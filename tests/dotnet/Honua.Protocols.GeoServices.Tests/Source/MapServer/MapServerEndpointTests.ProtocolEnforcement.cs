// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

public sealed partial class MapServerEndpointTests
{
    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateRenderer")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}/generateRenderer")]
    public async Task MapServer_GenerateRenderer_EnforcesMapServerProtocol()
    {
        var mapOnlyService = SeedSingleProtocolService("map-only-renderer", ServiceProtocols.MapServer);
        var featureOnlyService = SeedSingleProtocolService("fs-only-renderer", ServiceProtocols.FeatureServer);
        var classificationDef = Uri.EscapeDataString(
            """{"type":"classBreaksDef","classificationField":"objectid","classificationMethod":"esriClassifyEqualInterval","breakCount":3}""");

        await AssertRendererTypeAsync(
            $"/rest/services/{mapOnlyService}/MapServer/generateRenderer?layer={WebAppFixture.TestLayerId}&f=json",
            "simple");
        await AssertRendererTypeAsync(
            $"/rest/services/{mapOnlyService}/MapServer/{WebAppFixture.TestLayerId}/generateRenderer",
            "simple");
        await AssertRendererTypeAsync(
            $"/rest/services/{mapOnlyService}/MapServer/{WebAppFixture.TestLayerId}/generateRenderer?classificationDef={classificationDef}",
            "classBreaks");

        using var featureOnlyServiceResponse = await Fixture.Client.GetAsync(
            $"/rest/services/{featureOnlyService}/MapServer/generateRenderer?layer={WebAppFixture.TestLayerId}&f=json");
        await featureOnlyServiceResponse.AssertGeoServicesErrorAsync(404);

        using var featureOnlyLayerResponse = await Fixture.Client.GetAsync(
            $"/rest/services/{featureOnlyService}/MapServer/{WebAppFixture.TestLayerId}/generateRenderer");
        await featureOnlyLayerResponse.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}/queryAttachments")]
    public async Task MapServer_QueryAttachments_EnforcesMapServerProtocol()
    {
        var mapOnlyService = SeedSingleProtocolService("map-only-attach", ServiceProtocols.MapServer);
        var featureOnlyService = SeedSingleProtocolService("fs-only-attach", ServiceProtocols.FeatureServer);

        using var mapOnlyResponse = await Fixture.Client.GetAsync(
            $"/rest/services/{mapOnlyService}/MapServer/{WebAppFixture.TestLayerId}/queryAttachments?objectIds=1&f=json");
        var mapOnlyContent = await mapOnlyResponse.Content.ReadAsStringAsync();
        mapOnlyResponse.StatusCode.Should().Be(HttpStatusCode.OK, mapOnlyContent);
        using (var errorCheck = JsonDocument.Parse(mapOnlyContent))
        {
            errorCheck.RootElement.TryGetProperty("error", out _).Should().BeFalse(mapOnlyContent);
        }

        var queryResult = JsonSerializer.Deserialize(
            mapOnlyContent, FeatureServerJsonContext.Default.AttachmentQueryResponse);
        queryResult.Should().NotBeNull();
        queryResult!.AttachmentGroups.Should().ContainSingle(group => group.ParentObjectId == 1);

        using var featureOnlyResponse = await Fixture.Client.GetAsync(
            $"/rest/services/{featureOnlyService}/MapServer/{WebAppFixture.TestLayerId}/queryAttachments?objectIds=1&f=json");
        await featureOnlyResponse.AssertGeoServicesErrorAsync(404);
    }

    private async Task AssertRendererTypeAsync(string path, string expectedType)
    {
        using var response = await Fixture.Client.GetAsync(path);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        using var document = JsonDocument.Parse(content);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(content);
        document.RootElement.GetProperty("type").GetString().Should().Be(expectedType, content);
    }

    private string SeedSingleProtocolService(string prefix, string protocol)
    {
        var provider = Fixture.GetService<TestMetadataV2GraphProvider>();
        var snapshot = Fixture.GetCurrentV2GraphSnapshot();
        var serviceName = $"{prefix}-{Guid.NewGuid():N}";
        var serviceId = $"svc-{serviceName}";
        var basePublication = snapshot.Graph.Publications.First(publication =>
            publication.LayerIndex == WebAppFixture.TestLayerId &&
            ServiceProtocols.IsPreferredPublicationType(protocol, publication.PublicationType));
        var baseService = snapshot.Graph.Services.First(service =>
            string.Equals(service.Metadata.Id, basePublication.ServiceId, StringComparison.OrdinalIgnoreCase));

        var clonedService = baseService with
        {
            Metadata = baseService.Metadata with { Id = serviceId, Name = serviceName },
            Protocols = [protocol],
        };
        var clonedPublication = basePublication with
        {
            Metadata = basePublication.Metadata with
            {
                Id = $"pub-{serviceName}-{WebAppFixture.TestLayerId}",
                Name = $"{basePublication.Metadata.Name}-{serviceName}",
            },
            ServiceId = serviceId,
        };

        provider.SetGraph(snapshot.Graph with
        {
            Revision = snapshot.Graph.Revision + 1,
            Services = [.. snapshot.Graph.Services, clonedService],
            Publications = [.. snapshot.Graph.Publications, clonedPublication],
        }, schema: Fixture.CurrentSchema);

        return serviceName;
    }
}
