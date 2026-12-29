// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Catalog;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Query)]
public sealed class AdvertisedCatalogVisibilityTests
{
    private sealed record VisibilityTestTarget
    {
        public required MetadataV2Service Service { get; init; }
        public required MetadataV2Layer VisiblePublication { get; init; }
        public required MetadataV2Layer TargetPublication { get; init; }
        public required MetadataV2Object VisibleResource { get; init; }
        public required MetadataV2Object TargetResource { get; init; }
        public string ServiceName => Uri.EscapeDataString(Service.EffectivePublicName);
        public string VisibleOgcLayer => $"{Service.EffectivePublicName}:{VisibleResource.Metadata.Name.Replace(' ', '_')}";
        public string TargetOgcLayer => $"{Service.EffectivePublicName}:{TargetResource.Metadata.Name.Replace(' ', '_')}";
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/catalog")]
    [Endpoint("GET /api/v1/catalog/services/{serviceId}")]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items/{recordId}")]
    public async Task AdvertisedFalse_OmittedFromCatalogRecordsAndCapabilities_WhileDirectRequestsSucceed()
    {
        await using var fixture = CreateFixture();
        await fixture.InitializeAsync();

        var target = ConfigureUnadvertisedLayer(fixture);
        using var client = fixture.CreateClient();

        await AssertCatalogAndRecordsOmitLayerAsync(client, target);
        await AssertGeoServicesAndOgcApiOmitLayerAsync(client, target);
        await AssertOgcClassicCapabilitiesOmitLayerAsync(client, target);
        await AssertDirectRequestsSucceedAsync(client, target);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/catalog")]
    public async Task EnabledFalse_DirectRequestsFail()
    {
        await using var fixture = CreateFixture();
        await fixture.InitializeAsync();

        var target = ConfigureDisabledLayer(fixture);
        using var client = fixture.CreateClient();

        using var directFsQuery = await client.GetAsync($"/rest/services/{target.ServiceName}/FeatureServer/1/query?where=1=1&f=json");
        var fsBody = await directFsQuery.Content.ReadAsStringAsync();
        (directFsQuery.StatusCode != HttpStatusCode.OK || fsBody.Contains("\"error\"", StringComparison.Ordinal))
            .Should().BeTrue("a disabled layer must not be served by direct FeatureServer query");

        using var directOafItems = await client.GetAsync(
            $"/ogc/features/collections/{Uri.EscapeDataString(target.TargetPublication.Metadata.Id)}/items?limit=1");
        directOafItems.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var directOdataLayer = await client.GetAsync("/odata/Layers(1)");
        directOdataLayer.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var directWmsGetMap = await client.GetAsync(
            $"/ogc/services/{target.ServiceName}/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS={Uri.EscapeDataString(target.TargetOgcLayer)}&STYLES=&CRS=CRS:84&BBOX=-180,-90,180,90&WIDTH=64&HEIGHT=64&FORMAT=image/png");
        var wmsBody = await directWmsGetMap.Content.ReadAsStringAsync();
        (directWmsGetMap.StatusCode != HttpStatusCode.OK || wmsBody.Contains("ServiceException", StringComparison.Ordinal))
            .Should().BeTrue("a disabled layer must not be served by direct WMS GetMap");
    }

    [IntegrationTest]
    [SecurityTest]
    [Endpoint("GET /ogc/features/collections")]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items")]
    public async Task UnadvertisedRestrictedPrimary_WithAdvertisedPublicSecondary_DoesNotLeakInFeaturesOrRecords()
    {
        await using var fixture = CreateFixture();
        await fixture.InitializeAsync();

        var hiddenLayerName = ConfigureRestrictedPrimaryWithPublicSecondary(fixture);
        using var client = fixture.CreateClient();

        using var featuresResp = await client.GetAsync("/ogc/features/collections?f=json");
        var featuresBody = await featuresResp.Content.ReadAsStringAsync();
        featuresResp.StatusCode.Should().Be(HttpStatusCode.OK, featuresBody);
        featuresBody.Should().NotContain($"\"{hiddenLayerName}\"");
        featuresBody.Should().NotContain("pub-secondary-public");

        using var recordsResp = await client.GetAsync("/ogc/records/collections/honua-catalog/items?limit=100");
        var recordsBody = await recordsResp.Content.ReadAsStringAsync();
        recordsResp.StatusCode.Should().Be(HttpStatusCode.OK, recordsBody);
        recordsBody.Should().NotContain($"\"{hiddenLayerName}\"");
        recordsBody.Should().NotContain("layer:pub-secondary-public");
        recordsBody.Should().NotContain("layer:pub-primary-restricted");
    }

    private sealed record BoundaryPublicationSpec
    {
        public required string Id { get; init; }
        public required string DatasetId { get; init; }
        public required string ServiceId { get; init; }
        public required string BindingId { get; init; }
        public bool IsPrimary { get; init; }
        public bool Advertised { get; init; }
    }

    private static string ConfigureRestrictedPrimaryWithPublicSecondary(WebAppFixture fixture)
    {
        var initial = fixture.GetCurrentV2GraphSnapshot();
        var visiblePub = initial.Graph.Publications.First(p => p.LayerIndex == WebAppFixture.TestLayerId);
        var restrictedPub = initial.Graph.Publications.First(p => p.LayerIndex == 1 && p.ServiceId == visiblePub.ServiceId);
        var restrictedResource = initial.ResolveResource(restrictedPub)!;
        var restrictedBinding = initial.Graph.StorageBindings.First(b => b.ObjectId == restrictedResource.Metadata.Id);

        var restrictedSvc = BuildBoundaryService(
            "svc-canonical-restricted",
            "CanonicalRestricted",
            new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["canonical-restricted-role"] });
        var publicSecondarySvc = BuildBoundaryService(
            "svc-secondary-public",
            "SecondaryPublic",
            new AccessPolicy { AllowAnonymous = true });
        var extraPubs = BuildBoundaryPublications(restrictedResource.Metadata.Id, restrictedBinding.Metadata.Id);

        fixture.MutateV2Graph(graph => graph with
        {
            Resources = graph.Resources.Select(r =>
                r.Metadata.Id == restrictedResource.Metadata.Id
                    ? r with { AccessPolicy = new AccessPolicy { AllowAnonymous = true } }
                    : r).ToArray(),
            Services = [.. graph.Services, restrictedSvc, publicSecondarySvc],
            Publications = [.. graph.Publications.Where(p => p.ObjectId != restrictedResource.Metadata.Id), .. extraPubs],
        });

        return restrictedResource.Metadata.Name;
    }

    private static MetadataV2Layer[] BuildBoundaryPublications(string datasetId, string bindingId) =>
    [
        BuildBoundaryPublication(new BoundaryPublicationSpec
        {
            Id = "pub-primary-restricted",
            DatasetId = datasetId,
            ServiceId = "svc-canonical-restricted",
            BindingId = bindingId,
            IsPrimary = true,
            Advertised = false,
        }),
        BuildBoundaryPublication(new BoundaryPublicationSpec
        {
            Id = "pub-secondary-public",
            DatasetId = datasetId,
            ServiceId = "svc-secondary-public",
            BindingId = bindingId,
            IsPrimary = false,
            Advertised = true,
        }),
    ];

    private static MetadataV2Service BuildBoundaryService(string id, string publicName, AccessPolicy policy)
    {
        return new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = id, Name = publicName, Title = publicName },
            PublicName = publicName,
            ServiceType = MetadataV2ServiceType.OgcApiFeatures,
            Protocols = [ServiceProtocols.OgcFeatures, ServiceProtocols.FeatureServer],
            AccessPolicy = policy,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
    }

    private static MetadataV2Layer BuildBoundaryPublication(BoundaryPublicationSpec spec)
    {
        return new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = spec.Id, Name = spec.Id },
            ObjectId = spec.DatasetId,
            ServiceId = spec.ServiceId,
            StorageBindingId = spec.BindingId,
            LayerTypeValue = MetadataV2LayerType.OgcCollection,
            LayerIndex = 0,
            ServiceLocalId = spec.Id,
            IsPrimary = spec.IsPrimary,
            Advertised = spec.Advertised,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
    }

    private static VisibilityTestTarget ConfigureUnadvertisedLayer(WebAppFixture fixture)
        => MutateTargetLayer(fixture, static p => p with
        {
            Advertised = false,
            Status = p.Status with { Lifecycle = MetadataV2LifecycleStatus.Active },
        });

    private static VisibilityTestTarget ConfigureDisabledLayer(WebAppFixture fixture)
        => MutateTargetLayer(fixture, static p => p with
        {
            Advertised = true,
            Status = p.Status with { Lifecycle = MetadataV2LifecycleStatus.Retired },
        });

    private static VisibilityTestTarget MutateTargetLayer(
        WebAppFixture fixture,
        Func<MetadataV2Layer, MetadataV2Layer> transformTarget)
    {
        var initial = fixture.GetCurrentV2GraphSnapshot();
        var visiblePub = initial.Graph.Publications.First(p => p.LayerIndex == WebAppFixture.TestLayerId);
        var targetPub = initial.Graph.Publications.First(p => p.LayerIndex == 1 && p.ServiceId == visiblePub.ServiceId);
        var service = initial.Index.ServicesById[visiblePub.ServiceId];
        var targetResource = initial.ResolveResource(targetPub)!;
        var visibleResource = initial.ResolveResource(visiblePub)!;

        fixture.MutateV2Graph(graph => graph with
        {
            Resources = graph.Resources.Select(r =>
                r.Metadata.Id == targetResource.Metadata.Id || r.Metadata.Id == visibleResource.Metadata.Id
                    ? r with { AccessPolicy = new AccessPolicy { AllowAnonymous = true } }
                    : r).ToArray(),
            Services = graph.Services.Select(s =>
                string.Equals(s.Metadata.Name, service.Metadata.Name, StringComparison.OrdinalIgnoreCase)
                    ? s with
                    {
                        AccessPolicy = new AccessPolicy { AllowAnonymous = true },
                        Protocols = s.Metadata.Id == service.Metadata.Id ? ServiceProtocols.VectorDefaults : s.Protocols,
                    }
                    : s).ToArray(),
            Publications = graph.Publications.Select(p =>
                p.ObjectId == targetResource.Metadata.Id ? transformTarget(p) : p).ToArray(),
        });

        return new VisibilityTestTarget
        {
            Service = service,
            VisiblePublication = visiblePub,
            TargetPublication = targetPub,
            VisibleResource = visibleResource,
            TargetResource = targetResource,
        };
    }

    private static async Task AssertCatalogAndRecordsOmitLayerAsync(HttpClient client, VisibilityTestTarget target)
    {
        using var catalogResp = await client.GetAsync("/api/v1/catalog");
        var catalogBody = await catalogResp.Content.ReadAsStringAsync();
        catalogResp.StatusCode.Should().Be(HttpStatusCode.OK, catalogBody);
        catalogBody.Should().Contain(target.VisiblePublication.Metadata.Id);
        catalogBody.Should().NotContain(target.TargetPublication.Metadata.Id);

        using var serviceDetailResp = await client.GetAsync($"/api/v1/catalog/services/{Uri.EscapeDataString(target.Service.Metadata.Id)}");
        var serviceDetailBody = await serviceDetailResp.Content.ReadAsStringAsync();
        serviceDetailResp.StatusCode.Should().Be(HttpStatusCode.OK, serviceDetailBody);
        serviceDetailBody.Should().Contain(target.VisiblePublication.Metadata.Id);
        serviceDetailBody.Should().NotContain(target.TargetPublication.Metadata.Id);

        using var recordsResp = await client.GetAsync("/ogc/records/collections/honua-catalog/items?limit=100");
        var recordsBody = await recordsResp.Content.ReadAsStringAsync();
        recordsResp.StatusCode.Should().Be(HttpStatusCode.OK, recordsBody);
        recordsBody.Should().Contain($"layer:{target.VisiblePublication.Metadata.Id}");
        recordsBody.Should().NotContain($"layer:{target.TargetPublication.Metadata.Id}");

        using var hiddenRecordResp = await client.GetAsync(
            $"/ogc/records/collections/honua-catalog/items/{Uri.EscapeDataString($"layer:{target.TargetPublication.Metadata.Id}")}");
        hiddenRecordResp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static async Task AssertGeoServicesAndOgcApiOmitLayerAsync(HttpClient client, VisibilityTestTarget target)
    {
        using var fsMetaResp = await client.GetAsync($"/rest/services/{target.ServiceName}/FeatureServer?f=json");
        var fsMetaBody = await fsMetaResp.Content.ReadAsStringAsync();
        fsMetaResp.StatusCode.Should().Be(HttpStatusCode.OK, fsMetaBody);
        ReadGeoServicesLayerIds(fsMetaBody).Should().Contain(WebAppFixture.TestLayerId).And.NotContain(1);

        using var msMetaResp = await client.GetAsync($"/rest/services/{target.ServiceName}/MapServer?f=json");
        var msMetaBody = await msMetaResp.Content.ReadAsStringAsync();
        msMetaResp.StatusCode.Should().Be(HttpStatusCode.OK, msMetaBody);
        ReadGeoServicesLayerIds(msMetaBody).Should().Contain(WebAppFixture.TestLayerId).And.NotContain(1);

        var visibleName = target.VisibleResource.Metadata.Name;
        var hiddenName = target.TargetResource.Metadata.Name;
        foreach (var listingUrl in new[]
        {
            "/ogc/features/collections?f=json",
            "/ogc/tiles/collections?f=json",
            "/ogc/maps/collections?f=json",
            "/odata/Layers",
        })
        {
            using var resp = await client.GetAsync(listingUrl);
            var body = await resp.Content.ReadAsStringAsync();
            resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
            body.Should().Contain($"\"{visibleName}\"").And.NotContain($"\"{hiddenName}\"");
        }
    }

    private static async Task AssertOgcClassicCapabilitiesOmitLayerAsync(HttpClient client, VisibilityTestTarget target)
    {
        using var wmsCapsResp = await client.GetAsync($"/ogc/services/{target.ServiceName}/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetCapabilities");
        var wmsCapsBody = await wmsCapsResp.Content.ReadAsStringAsync();
        wmsCapsResp.StatusCode.Should().Be(HttpStatusCode.OK, wmsCapsBody);
        wmsCapsBody.Should().Contain($"<Name>{target.VisibleOgcLayer}</Name>").And.NotContain($"<Name>{target.TargetOgcLayer}</Name>");

        using var wmtsCapsResp = await client.GetAsync($"/ogc/services/{target.ServiceName}/wmts?SERVICE=WMTS&VERSION=1.0.0&REQUEST=GetCapabilities");
        var wmtsCapsBody = await wmtsCapsResp.Content.ReadAsStringAsync();
        wmtsCapsResp.StatusCode.Should().Be(HttpStatusCode.OK, wmtsCapsBody);
        wmtsCapsBody.Should().Contain($"<ows:Identifier>{target.VisibleOgcLayer}</ows:Identifier>").And.NotContain($"<ows:Identifier>{target.TargetOgcLayer}</ows:Identifier>");

        using var wfsCapsResp = await client.GetAsync("/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetCapabilities");
        var wfsCapsBody = await wfsCapsResp.Content.ReadAsStringAsync();
        wfsCapsResp.StatusCode.Should().Be(HttpStatusCode.OK, wfsCapsBody);
        wfsCapsBody.Should().Contain($"<Name>{target.VisibleOgcLayer}</Name>").And.NotContain($"<Name>{target.TargetOgcLayer}</Name>");
    }

    private static async Task AssertDirectRequestsSucceedAsync(HttpClient client, VisibilityTestTarget target)
    {
        using var directFsQuery = await client.GetAsync($"/rest/services/{target.ServiceName}/FeatureServer/1/query?where=1=1&f=json");
        directFsQuery.StatusCode.Should().Be(HttpStatusCode.OK, await directFsQuery.Content.ReadAsStringAsync());

        using var directOafItems = await client.GetAsync(
            $"/ogc/features/collections/{Uri.EscapeDataString(target.TargetPublication.Metadata.Id)}/items?limit=1");
        directOafItems.StatusCode.Should().Be(HttpStatusCode.OK, await directOafItems.Content.ReadAsStringAsync());

        using var directOdataLayer = await client.GetAsync("/odata/Layers(1)");
        directOdataLayer.StatusCode.Should().Be(HttpStatusCode.OK, await directOdataLayer.Content.ReadAsStringAsync());

        using var directWmsGetMap = await client.GetAsync(
            $"/ogc/services/{target.ServiceName}/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS={Uri.EscapeDataString(target.TargetOgcLayer)}&STYLES=&CRS=CRS:84&BBOX=-180,-90,180,90&WIDTH=64&HEIGHT=64&FORMAT=image/png");
        directWmsGetMap.StatusCode.Should().Be(HttpStatusCode.OK, await directWmsGetMap.Content.ReadAsStringAsync());

        using var directWfsGetFeature = await client.GetAsync(
            $"/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES={Uri.EscapeDataString(target.TargetOgcLayer)}&COUNT=1");
        directWfsGetFeature.StatusCode.Should().Be(HttpStatusCode.OK, await directWfsGetFeature.Content.ReadAsStringAsync());
    }

    private static WebAppFixture CreateFixture()
        => new WebAppFixture().WithTestLicense(HonuaEdition.Pro).ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });

    private static int[] ReadGeoServicesLayerIds(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var ids = new List<int>();
        foreach (var prop in new[] { "layers", "tables" })
        {
            if (doc.RootElement.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in arr.EnumerateArray())
                {
                    if (entry.TryGetProperty("id", out var id) && id.TryGetInt32(out var val))
                    {
                        ids.Add(val);
                    }
                }
            }
        }

        return ids.ToArray();
    }
}
