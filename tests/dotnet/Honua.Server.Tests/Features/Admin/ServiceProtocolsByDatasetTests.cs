// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Tests.Features.Security;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.Update)]
public sealed class ServiceProtocolsByDatasetTests(RasterCatalogFixture fixture) : IClassFixture<RasterCatalogFixture>
{
    private static readonly string[] _requested = [ServiceProtocols.FeatureServer, ServiceProtocols.OgcFeatures, ServiceProtocols.Grpc, ServiceProtocols.ImageServer];

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/protocols")]
    public async Task ServicesOfOneName_EachGetTheProtocolsTheyCanServe()
    {
        fixture.PublishCatalog();

        var (status, enabled, message) = await SaveAsync(_requested);

        status.Should().Be(HttpStatusCode.OK);
        enabled.Should().BeEquivalentTo(_requested);
        ProtocolsOf(RasterCatalogFixture.FeatureService).Should().BeEquivalentTo(_requested);
        ProtocolsOf(RasterCatalogFixture.RasterService).Should().Equal(ServiceProtocols.ImageServer);
        message.Should().Contain(RasterCatalogFixture.RasterService).And.Contain("FeatureServer, OgcFeatures, Grpc")
            .And.NotContain(RasterCatalogFixture.FeatureService);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/protocols")]
    public async Task RasterOnlyService_ReportsTheProtocolsThatWereSaved()
    {
        PublishTogether(RasterCatalogFixture.RasterDataset);

        var (status, enabled, _) = await SaveAsync(_requested);

        status.Should().Be(HttpStatusCode.OK);
        enabled.Should().Equal(ServiceProtocols.ImageServer);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/protocols")]
    public async Task RasterOnlyService_RefusesAListThatServesNoRaster()
    {
        PublishTogether(RasterCatalogFixture.RasterDataset);
        var before = ProtocolsOf(RasterCatalogFixture.FeatureService);

        var (status, _, _) = await SaveAsync([ServiceProtocols.FeatureServer]);

        status.Should().Be(HttpStatusCode.BadRequest);
        ProtocolsOf(RasterCatalogFixture.FeatureService).Should().Equal(before);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/protocols")]
    public async Task ServiceOfFeaturesAndRasters_GetsTheWholeList()
    {
        PublishTogether(RasterCatalogFixture.FeatureDataset, RasterCatalogFixture.RasterDataset);

        var (status, enabled, _) = await SaveAsync(_requested);

        status.Should().Be(HttpStatusCode.OK);
        enabled.Should().BeEquivalentTo(_requested);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/protocols")]
    public async Task RasterOnlyService_SavesTheRequestedProtocolsItHas()
    {
        PublishTogether(RasterCatalogFixture.RasterDataset);
        fixture.App.MutateV2Graph(static graph => graph with
        {
            Services = [.. graph.Services.Select(static service => service with { Protocols = [ServiceProtocols.OgcFeatures, ServiceProtocols.Stac] })],
        });

        var (_, enabled, _) = await SaveAsync([ServiceProtocols.OgcFeatures, ServiceProtocols.Stac, ServiceProtocols.Grpc]);

        enabled.Should().BeEquivalentTo([ServiceProtocols.OgcFeatures, ServiceProtocols.Stac]);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/protocols")]
    public async Task RasterLayer_IsReadOnlyWhateverItsServiceEnables()
    {
        await fixture.RestoreAsync();
        var stored = await fixture.StoredAsync();
        fixture.PublishForEditing(new AccessPolicy { AllowAnonymous = true, AllowAnonymousWrite = true });
        var rasterLayers = LayersOf(RasterCatalogFixture.RasterService);
        PublishLayers([]);

        string[] saved = [ServiceProtocols.OgcFeatures, ServiceProtocols.ImageServer];
        var (status, _, _) = await SaveAsync(saved, RasterCatalogFixture.RasterServiceName);
        status.Should().Be(HttpStatusCode.OK);
        ProtocolsOf(RasterCatalogFixture.RasterService).Should().BeEquivalentTo(saved);

        PublishLayers(rasterLayers);
        using var client = fixture.App.CreateClient();
        using var response = await client.DeleteAsync("/ogc/features/collections/0/items/1");

        (await fixture.StoredAsync()).Should().Be(stored);
        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
    }

    private MetadataV2Layer[] LayersOf(string serviceId)
        => [.. fixture.App.GetCurrentV2GraphSnapshot().Graph.Publications.Where(layer => layer.ServiceId == serviceId)];

    private void PublishLayers(MetadataV2Layer[] layers)
        => fixture.App.MutateV2Graph(graph => graph with { Publications = layers });

    // One service named "test" that publishes the given datasets.
    private void PublishTogether(params string[] datasets)
    {
        fixture.PublishCatalog();
        fixture.App.MutateV2Graph(graph =>
        {
            var layers = datasets.Select((dataset, index) =>
                graph.Publications.First(layer => layer.ResourceId == dataset) with { ServiceId = RasterCatalogFixture.FeatureService, LayerIndex = index });
            return graph with
            {
                Services =
                [
                    graph.Services.Single(static service => service.Metadata.Id == RasterCatalogFixture.FeatureService)
                        with { Protocols = [ServiceProtocols.ImageServer] },
                ],
                Publications = [.. layers],
            };
        });
    }

    private IReadOnlyList<string> ProtocolsOf(string serviceId)
        => fixture.App.GetCurrentV2GraphSnapshot().Graph.Services.Single(service => service.Metadata.Id == serviceId).Protocols;

    private async Task<(HttpStatusCode Status, string?[] Enabled, string? Message)> SaveAsync(string[] protocols, string serviceName = "test")
    {
        using var admin = fixture.App.CreateAdminClient();
        using var content = new StringContent(JsonSerializer.Serialize(new { enabledProtocols = protocols }), Encoding.UTF8, "application/json");
        using var response = await admin.PutAsync($"/api/v1/admin/services/{serviceName}/protocols", content);
        if (!response.IsSuccessStatusCode)
        {
            return (response.StatusCode, [], null);
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var enabled = document.RootElement.GetProperty("data").GetProperty("enabledProtocols").EnumerateArray();
        var message = document.RootElement.TryGetProperty("message", out var text) ? text.GetString() : null;
        return (response.StatusCode, [.. enabled.Select(static protocol => protocol.GetString())], message);
    }
}
