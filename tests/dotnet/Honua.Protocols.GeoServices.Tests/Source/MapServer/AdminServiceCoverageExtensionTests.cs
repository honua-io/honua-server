// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Collection("Database.GeoServicesMapServer")]
[Protocol(TestProtocols.MapServer)]
public sealed class AdminServiceCoverageExtensionTests : MapServerEndpointTestBase
{
    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /admin/services/{serviceName}.{serviceType}")]
    public async Task AdminServiceResource_ImageServerWithoutWcs_OmitsCoverageExtension()
    {
        PublishTestServiceWithoutWcs();

        var response = await Fixture.Client.GetAsync($"/admin/services/{WebAppFixture.TestServiceId}.MapServer?f=json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var json = JsonDocument.Parse(content);
        json.RootElement.GetProperty("extensions").EnumerateArray()
            .Select(extension => extension.GetProperty("typeName").GetString())
            .Should().Contain("FeatureServer").And.NotContain("WCSServer");
    }

    private void PublishTestServiceWithoutWcs()
    {
        string[] protocols =
        [
            MetadataV2ServiceProtocols.FeatureServer,
            MetadataV2ServiceProtocols.MapServer,
            MetadataV2ServiceProtocols.ImageServer,
        ];
        var graph = Fixture.GetCurrentV2GraphSnapshot().Graph;
        var services = graph.Services
            .Select(service => service.Metadata.Name == WebAppFixture.TestServiceId
                ? service with { Protocols = protocols }
                : service)
            .ToArray();
        Fixture.GetService<TestMetadataV2GraphProvider>()
            .SetGraph(graph with { Revision = graph.Revision + 1, Services = services }, schema: Fixture.CurrentSchema);
    }
}
