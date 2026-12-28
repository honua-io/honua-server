// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed partial class LayerProtocolEndpointsTests
{
    private const string ServiceName = "layer_proto_svc";
    private const string AdminPassword = "layer-protocol-test-admin-password";
    private static readonly AccessPolicy Anonymous = new() { AllowAnonymous = true };

    private static readonly MetadataV2Field[] Fields =
    [
        new() { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
        new() { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
        new() { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = false },
    ];

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/protocols")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/protocols")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task UpdateLayerProtocols_DisableWfsOnOneLayer_HidesFromWfsAndKeepsWmsAndOtherLayer()
    {
        var provider = BuildTwoLayerProvider();
        await WithFixtureAsync(provider, async fixture =>
        {
            using var admin = fixture.CreateClient(
                client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

            using var putResponse = await admin.PutAsJsonAsync(
                $"/api/v1/admin/services/{ServiceName}/layers/0/protocols",
                new { disabledProtocols = new[] { "wfs20" } });
            var putBody = await putResponse.Content.ReadAsStringAsync();
            putResponse.StatusCode.Should().Be(HttpStatusCode.OK, putBody);
            AssertWfsDisabledState(putBody);

            var layer0 = await admin.GetStringAsync($"/api/v1/admin/services/{ServiceName}/layers/0/protocols");
            AssertWfsDisabledState(layer0);

            var layer1 = await admin.GetStringAsync($"/api/v1/admin/services/{ServiceName}/layers/1/protocols");
            AssertWfsEnabledState(layer1);

            await AssertWfsCapabilitiesAndFeatureAsync(fixture.Client);
            await AssertWmsCapabilitiesIncludeBothLayersAsync(fixture.Client);
        });
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/protocols")]
    public async Task UpdateLayerProtocols_UnknownProtocol_ReturnsBadRequest()
    {
        await WithFixtureAsync(BuildTwoLayerProvider(), async fixture =>
        {
            using var admin = fixture.CreateClient(
                client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

            using var response = await admin.PutAsJsonAsync(
                $"/api/v1/admin/services/{ServiceName}/layers/0/protocols",
                new { disabledProtocols = new[] { "NotARealProtocol" } });

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        });
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/protocols")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/protocols")]
    public async Task LayerProtocols_UnknownLayerOrMissingBody_ReturnsExpectedStatus()
    {
        await WithFixtureAsync(BuildTwoLayerProvider(), async fixture =>
        {
            using var admin = fixture.CreateClient(
                client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

            using var missing = await admin.GetAsync($"/api/v1/admin/services/{ServiceName}/layers/99/protocols");
            missing.StatusCode.Should().Be(HttpStatusCode.NotFound);

            using var missingBody = await admin.PutAsJsonAsync(
                $"/api/v1/admin/services/{ServiceName}/layers/0/protocols",
                new { });
            missingBody.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        });
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/protocols")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/protocols")]
    public async Task UpdateLayerProtocols_SameResourceAtTwoIndices_UpdatesOnlyAddressedLayer()
    {
        var provider = BuildTwoIndexSameResourceProvider();
        await WithFixtureAsync(provider, async fixture =>
        {
            using var admin = fixture.CreateClient(
                client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

            using var putResponse = await admin.PutAsJsonAsync(
                $"/api/v1/admin/services/{ServiceName}/layers/0/protocols",
                new { disabledProtocols = new[] { "Wfs20" } });
            putResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            AssertWfsDisabledState(await putResponse.Content.ReadAsStringAsync());

            var otherIndex = await admin.GetStringAsync($"/api/v1/admin/services/{ServiceName}/layers/2/protocols");
            AssertWfsEnabledState(otherIndex);
        });
    }

    private static async Task AssertWfsCapabilitiesAndFeatureAsync(HttpClient client)
    {
        using var capsResponse = await client.GetAsync("/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0");
        var capsXml = await capsResponse.Content.ReadAsStringAsync();
        capsResponse.StatusCode.Should().Be(HttpStatusCode.OK, capsXml);

        var names = XDocument.Parse(capsXml)
            .Descendants()
            .Where(static el => el.Name.LocalName == "FeatureType")
            .Select(static el => el.Elements().First(static child => child.Name.LocalName == "Name").Value)
            .ToArray();
        names.Should().NotContain(name => name.EndsWith("parcels", StringComparison.OrdinalIgnoreCase));
        names.Should().Contain(name => name.EndsWith("streams", StringComparison.OrdinalIgnoreCase));

        using var featureResponse = await client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={ServiceName}:parcels");
        featureResponse.IsSuccessStatusCode.Should().BeFalse();
    }

    private static async Task AssertWmsCapabilitiesIncludeBothLayersAsync(HttpClient client)
    {
        using var wmsResponse = await client.GetAsync(
            $"/rest/services/{ServiceName}/MapServer/WMS?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0");
        var wmsXml = await wmsResponse.Content.ReadAsStringAsync();
        wmsResponse.StatusCode.Should().Be(HttpStatusCode.OK, wmsXml);

        var layerNames = XDocument.Parse(wmsXml)
            .Descendants()
            .Where(static el => el.Name.LocalName == "Layer")
            .Select(static el => el.Elements().FirstOrDefault(static child => child.Name.LocalName == "Name")?.Value)
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .ToArray();
        layerNames.Should().Contain(name => name!.Contains("parcels", StringComparison.OrdinalIgnoreCase));
        layerNames.Should().Contain(name => name!.Contains("streams", StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertWfsDisabledState(string json)
    {
        var (disabled, effective) = ReadProtocolLists(json);
        disabled.Should().BeEquivalentTo(["Wfs20"]);
        effective.Should().Contain(ServiceProtocols.Wms);
        effective.Should().NotContain(ServiceProtocols.Wfs20);
    }

    private static void AssertWfsEnabledState(string json)
    {
        var (disabled, effective) = ReadProtocolLists(json);
        disabled.Should().BeEmpty();
        effective.Should().Contain(ServiceProtocols.Wms);
        effective.Should().Contain(ServiceProtocols.Wfs20);
    }

    private static (string[] Disabled, string[] Effective) ReadProtocolLists(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");
        var disabled = data.GetProperty("disabledProtocols").EnumerateArray().Select(static e => e.GetString()!).ToArray();
        var effective = data.GetProperty("effectiveProtocols").EnumerateArray().Select(static e => e.GetString()!).ToArray();
        return (disabled, effective);
    }

    private static async Task WithFixtureAsync(
        TestMetadataV2GraphProvider provider,
        Func<WebAppFixture, Task> body,
        Action<IServiceCollection>? configureServices = null)
    {
        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder => builder
                .UseSetting("HONUA_DEV_AUTH", "false")
                .UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword))
            .ReplaceService<IMetadataV2GraphProvider>(provider)
            .ReplaceService<IMetadataV2GraphStore>(provider);
        if (configureServices is not null)
        {
            fixture.ConfigureServices(configureServices);
        }
        try
        {
            await fixture.InitializeAsync();
            await body(fixture);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static TestMetadataV2GraphProvider BuildTwoLayerProvider()
    {
        var spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.Point,
        };
        var builder = new TestMetadataV2GraphBuilder()
            .AddResource("res-parcels", "parcels", MetadataV2ObjectType.FeatureDataset, accessPolicy: Anonymous, fields: Fields, spatial: spatial)
            .AddResource("res-streams", "streams", MetadataV2ObjectType.FeatureDataset, accessPolicy: Anonymous, fields: Fields, spatial: spatial)
            .AddStorageBinding("binding-parcels", "res-parcels", "features", storageLayerId: WebAppFixture.TestLayerId)
            .AddStorageBinding("binding-streams", "res-streams", "projected_metadata_layer", storageLayerId: ProjectedExtentLayerCatalog.LayerId)
            .AddService(
                "svc-layer-proto",
                ServiceName,
                protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.MapServer, ServiceProtocols.Wfs20, ServiceProtocols.Wms],
                accessPolicy: Anonymous)
            .AddPublication(
                "pub-parcels",
                "svc-layer-proto",
                "res-parcels",
                layerIndex: 0,
                storageBindingId: "binding-parcels",
                serviceLocalId: "parcels",
                publicationType: MetadataV2LayerType.WfsFeatureType,
                isPrimary: true)
            .AddPublication(
                "pub-streams",
                "svc-layer-proto",
                "res-streams",
                layerIndex: 1,
                storageBindingId: "binding-streams",
                serviceLocalId: "streams",
                publicationType: MetadataV2LayerType.WfsFeatureType,
                isPrimary: true);
        return new TestMetadataV2GraphProvider(builder.Build());
    }

    private static TestMetadataV2GraphProvider BuildTwoIndexSameResourceProvider()
    {
        var spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.Point,
        };
        var builder = new TestMetadataV2GraphBuilder()
            .AddResource("res-parcels", "parcels", MetadataV2ObjectType.FeatureDataset, accessPolicy: Anonymous, fields: Fields, spatial: spatial)
            .AddStorageBinding("binding-parcels", "res-parcels", "features", storageLayerId: WebAppFixture.TestLayerId)
            .AddService(
                "svc-layer-proto",
                ServiceName,
                protocols: [ServiceProtocols.Wfs20, ServiceProtocols.Wms],
                accessPolicy: Anonymous)
            .AddPublication("pub-parcels-0", "svc-layer-proto", "res-parcels", layerIndex: 0, storageBindingId: "binding-parcels", serviceLocalId: "parcels", publicationType: MetadataV2LayerType.WfsFeatureType, isPrimary: true)
            .AddPublication("pub-parcels-2", "svc-layer-proto", "res-parcels", layerIndex: 2, storageBindingId: "binding-parcels", serviceLocalId: "parcels_alt", publicationType: MetadataV2LayerType.WfsFeatureType, isPrimary: false);
        return new TestMetadataV2GraphProvider(builder.Build());
    }
}
